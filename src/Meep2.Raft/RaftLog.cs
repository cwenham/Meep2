namespace Meep2.Raft;

/// <summary>
/// The log since the last snapshot, in memory, with how far it's saved, committed and handed out to apply. Raft's log
/// here holds membership, leadership and <c>Change</c>'s transitions, not busy state (raft.md), and is compacted at a
/// megabyte or so, so memory is the right place for it.
/// </summary>
internal sealed class RaftLog
{
    private readonly List<Entry> _entries = [];

    public RaftLog(Snapshot snapshot, IReadOnlyList<Entry> entries, long commit)
    {
        Snapshot = snapshot;
        var expected = snapshot.Meta.Index + 1;
        foreach (var entry in entries)
        {
            if (entry.Index != expected++)
                throw new ArgumentException($"The entries don't follow on from index {snapshot.Meta.Index} without gaps.", nameof(entries));
            _entries.Add(entry);
        }
        Stable = Last;
        Committed = Math.Clamp(commit, snapshot.Meta.Index, Last);
        Applied = snapshot.Meta.Index;
    }

    /// <summary>The latest snapshot, whose data is sent to followers too far behind.</summary>
    public Snapshot Snapshot { get; private set; }

    /// <summary>A snapshot from the leader not yet handed to the host to save.</summary>
    public Snapshot? Unsaved { get; private set; }

    public long First => Snapshot.Meta.Index + 1;

    public long Last => Snapshot.Meta.Index + _entries.Count;

    public long LastTerm => _entries.Count > 0 ? _entries[^1].Term : Snapshot.Meta.Term;

    /// <summary>The highest index the host has saved.</summary>
    public long Stable { get; private set; }

    /// <summary>The highest index known to be committed.</summary>
    public long Committed { get; private set; }

    /// <summary>The highest index handed to the host to apply.</summary>
    public long Applied { get; private set; }

    /// <summary>The term of the entry at an index, or null if the log doesn't have it (compacted, or not there yet).</summary>
    public long? TermAt(long index)
    {
        if (index == Snapshot.Meta.Index)
            return Snapshot.Meta.Term;
        if (index < Snapshot.Meta.Index || index > Last)
            return null;
        return _entries[(int)(index - First)].Term;
    }

    public Entry At(long index) => _entries[(int)(index - First)];

    public bool Matches(long index, long term) => TermAt(index) == term;

    /// <summary>Whether a log ending at this index and term is at least as up to date as this one (§5.4.1).</summary>
    public bool IsUpToDate(long index, long term) => term > LastTerm || (term == LastTerm && index >= Last);

    /// <summary>Entries from <paramref name="from"/>, up to about <paramref name="maxBytes"/>, but always one if there is one.</summary>
    public List<Entry> Slice(long from, long through, int maxBytes)
    {
        var slice = new List<Entry>();
        var bytes = 0;
        for (var i = Math.Max(from, First); i <= Math.Min(through, Last); i++)
        {
            var entry = At(i);
            bytes += entry.Size;
            if (slice.Count > 0 && bytes > maxBytes)
                break;
            slice.Add(entry);
        }
        return slice;
    }

    /// <summary>The leader's own entries, stamped already.</summary>
    public void Append(Entry entry)
    {
        if (entry.Index != Last + 1)
            throw new InvalidOperationException($"Entry {entry.Index} doesn't follow {Last}.");
        _entries.Add(entry);
    }

    /// <summary>
    /// A leader's entries after <paramref name="prevIndex"/>: null if this log has no entry there of
    /// <paramref name="prevTerm"/>; otherwise the index of the last of them, after cutting off any entries of this
    /// log that disagree (§5.3). Says whether a configuration was cut off.
    /// </summary>
    public long? TryAppend(long prevIndex, long prevTerm, IReadOnlyList<Entry> entries, out bool cutConfiguration)
    {
        cutConfiguration = false;
        if (!Matches(prevIndex, prevTerm))
            return null;
        var lastNew = prevIndex + entries.Count;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Index != prevIndex + 1 + i)
                throw new InvalidOperationException("A leader's entries don't follow on without gaps.");
            if (entry.Index <= Snapshot.Meta.Index)
                continue; // covered by the snapshot, which matches
            if (entry.Index <= Last)
            {
                if (TermAt(entry.Index) == entry.Term)
                    continue;
                if (entry.Index <= Committed)
                    throw new InvalidOperationException($"A leader's entry {entry.Index}@{entry.Term} disagrees with committed {entry.Index}@{TermAt(entry.Index)}: that can't happen in Raft.");
                cutConfiguration = CutFrom(entry.Index);
            }
            for (var j = i; j < entries.Count; j++)
                _entries.Add(entries[j]);
            break;
        }
        return lastNew;
    }

    // Takes off every entry from index on. Says whether one of them was a configuration.
    private bool CutFrom(long index)
    {
        var at = (int)(index - First);
        var cut = false;
        for (var i = at; i < _entries.Count; i++)
            cut |= _entries[i].Kind == EntryKind.Configuration;
        _entries.RemoveRange(at, _entries.Count - at);
        Stable = Math.Min(Stable, index - 1);
        return cut;
    }

    public void CommitTo(long index)
    {
        if (index > Committed)
        {
            if (index > Last)
                throw new InvalidOperationException($"Can't commit {index}, past the log's last entry {Last}.");
            Committed = index;
        }
    }

    /// <summary>The largest index at or below <paramref name="index"/> whose term is at most <paramref name="term"/>, for skipping a term at a time when logs disagree.</summary>
    public long ConflictHint(long index, long term)
    {
        var i = Math.Min(index, Last);
        while (i > Snapshot.Meta.Index && TermAt(i) > term)
            i--;
        return i;
    }

    /// <summary>Entries not yet handed to the host to save.</summary>
    public IReadOnlyList<Entry> Unstable() => Stable >= Last ? [] : _entries.GetRange((int)(Stable + 1 - First), (int)(Last - Stable));

    /// <summary>Entries committed and not yet handed to the host to apply.</summary>
    public IReadOnlyList<Entry> ToApply()
    {
        var through = Committed;
        if (Applied >= through)
            return [];
        return _entries.GetRange((int)(Applied + 1 - First), (int)(through - Applied));
    }

    public Snapshot? TakeUnsaved()
    {
        var unsaved = Unsaved;
        Unsaved = null;
        return unsaved;
    }

    /// <summary>The host has saved entries through <paramref name="index"/> of <paramref name="term"/>, and applied through <paramref name="applied"/>.</summary>
    public void Saved(long index, long term, long applied)
    {
        // A cut that came after the Ready was taken can make the saved entry one that's gone.
        if (index > Stable && TermAt(index) == term)
            Stable = index;
        if (applied > Applied)
            Applied = Math.Min(applied, Committed);
    }

    /// <summary>
    /// A snapshot from the leader. If this log has its last entry, only the commit index moves, as etcd does; otherwise
    /// the log is replaced by it, for the host to save and restore. Says whether it replaced the log.
    /// </summary>
    public bool Restore(Snapshot snapshot)
    {
        var meta = snapshot.Meta;
        if (meta.Index <= Committed)
            return false;
        if (Matches(meta.Index, meta.Term))
        {
            CommitTo(meta.Index);
            return false;
        }
        _entries.Clear();
        Snapshot = snapshot;
        Unsaved = snapshot;
        Stable = Committed = Applied = meta.Index;
        return true;
    }

    /// <summary>
    /// The host has written a snapshot of the state machine as of <paramref name="index"/>, which must be applied: the
    /// entries it covers are let go.
    /// </summary>
    public void Compact(long index, Configuration configuration, ReadOnlyMemory<byte> data)
    {
        if (index <= Snapshot.Meta.Index)
            return;
        if (index > Applied)
            throw new InvalidOperationException($"Can't compact to {index}, past what's applied ({Applied}).");
        var term = TermAt(index)!.Value;
        _entries.RemoveRange(0, (int)(index - First + 1));
        Snapshot = new Snapshot(new SnapshotMeta(index, term, configuration), data);
    }

    /// <summary>The configuration in effect at an index: the last configuration entry at or before it, or the snapshot's.</summary>
    public (Configuration Configuration, long Index) ConfigurationAt(long index)
    {
        for (var i = Math.Min(index, Last); i > Snapshot.Meta.Index; i--)
        {
            var entry = At(i);
            if (entry.Kind == EntryKind.Configuration)
                return (entry.Configuration!, i);
        }
        return (Snapshot.Meta.Configuration, Snapshot.Meta.Index);
    }
}

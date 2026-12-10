using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Meep2.SDK.State;

/// <summary>
/// A value for each key, which every daemon running a merged pipeline writes, where the latest write wins (merging.md,
/// Q588): each write is stamped with the daemon's hybrid clock and its ID (<see cref="LatestValue{T}"/>), and a removal
/// is kept as a tombstone, so it wins over the writes before it, until it's older than
/// <see cref="ModuleState.TombstonesKept"/> (Q596). Outside a merged pipeline it's a map like any other.
/// </summary>
/// <remarks>
/// Use it from the module's own turn, as a <see cref="StateMap{TKey, TValue}"/>: what other daemons wrote is merged in on
/// that turn too, and <see cref="Merged"/> says which keys it changed.
/// </remarks>
/// <typeparam name="TKey">The key: text, a whole number or a GUID.</typeparam>
/// <typeparam name="TValue">The value: a type <see cref="StateWriter.Write{T}"/> knows.</typeparam>
public sealed class StateLatest<TKey, TValue> : StateContainer, IStateMap<TKey, TValue>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Slot> _slots = [];
    private readonly HashSet<TKey> _changed = [];
    private int _live;

    internal StateLatest(ModuleState owner, string name, StateOptions options)
        : base(owner, name, options)
    {
        CheckKey(typeof(TKey));
        if (StateCodec<TValue>.WhyNot is { } why)
            throw new NotSupportedException(why);
    }

    /// <summary>
    /// What orders a value before its clock stamp does, such as when an <c>Expect</c> key was seen, so a later sighting
    /// wins wherever it was written (Q595); null for none. A removal is ranked at the time it was made, or the rank of
    /// the value it removed if that's later. Set it before anything is merged.
    /// </summary>
    public Func<TValue, long>? Rank { get; set; }

    /// <summary>Called on the module's turn with each key that merging changed, whether to a value or a removal.</summary>
    public Action<TKey>? Merged { get; set; }

    /// <inheritdoc/>
    public override int Count => _live;

    /// <inheritdoc/>
    public TValue this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"{key} isn't held.");
        set => Set(key, value);
    }

    /// <inheritdoc/>
    public IEnumerable<TKey> Keys => _slots.Where(s => !s.Value.Latest.Removed).Select(s => s.Key);

    /// <inheritdoc/>
    public IEnumerable<TValue> Values => _slots.Values.Where(s => !s.Latest.Removed).Select(s => s.Latest.Value!);

    public override bool Merges => true;

    public override string Kind => "latest";

    internal override bool HasChanges => _changed.Count > 0;

    private protected override IEnumerable<object> EntryKeys() => _slots.Where(s => !s.Value.Latest.Removed).Select(s => (object)s.Key);

    internal override Type ValueType => typeof(TValue);

    public override int Tombstones => _slots.Count - _live;

    public override int Writers
    {
        get
        {
            lock (Owner.Sync)
                return _slots.Values.Select(s => s.Latest.Replica).Distinct(StringComparer.Ordinal).Count();
        }
    }

    /// <summary>A key's value with its stamp, tombstones included, or null.</summary>
    public LatestValue<TValue>? LatestOf(TKey key) => _slots.TryGetValue(key, out var slot) ? slot.Latest : null;

    /// <inheritdoc/>
    public bool ContainsKey(TKey key) => _slots.TryGetValue(key, out var slot) && !slot.Latest.Removed;

    /// <inheritdoc/>
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (_slots.TryGetValue(key, out var slot) && !slot.Latest.Removed)
        {
            value = slot.Latest.Value!;
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Sets a key's value, stamped now, as this daemon. A value ranked lower than the one held, which another daemon
    /// wrote, doesn't take its place: <see cref="Merged"/> is told, so the module takes the one held (Q595).
    /// </summary>
    public void Set(TKey key, TValue value)
    {
        var lower = false;
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out var existed);
            var written = new LatestValue<TValue>(Rank?.Invoke(value) ?? 0, Owner.Clock.Now(), Owner.Replica, false, value);
            if (existed && !written.After(slot.Latest))
            {
                lower = true;
            }
            else
            {
                if (!existed || slot.Latest.Removed)
                    _live++;
                slot.Latest = written;
                Mark(key);
            }
        }
        if (lower)
            Merged?.Invoke(key);
    }

    /// <summary>Stamps a key's value again, as a value changed in place. A key not held is ignored.</summary>
    public void Changed(TKey key)
    {
        if (TryGetValue(key, out var value))
            Set(key, value);
    }

    /// <summary>Removes a key, leaving a tombstone. Returns whether it was there.</summary>
    public bool Remove(TKey key)
    {
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, key);
            if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot) || slot.Latest.Removed)
                return false;
            var rank = Rank is null ? 0 : Math.Max(slot.Latest.Rank, Owner.Time.GetUtcNow().UtcTicks);
            slot.Latest = new LatestValue<TValue>(rank, Owner.Clock.Now(), Owner.Replica, true, default);
            _live--;
            Mark(key);
            return true;
        }
    }

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        foreach (var (key, slot) in _slots)
        {
            if (!slot.Latest.Removed)
                yield return new KeyValuePair<TKey, TValue>(key, slot.Latest.Value!);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal override void RemoveAll()
    {
        lock (Owner.Sync)
        {
            if (Tracking)
            {
                foreach (var key in _slots.Keys)
                    _changed.Add(key);
                if (_slots.Count > 0)
                    NoteChange();
            }
            _slots.Clear();
            _live = 0;
            Bytes = 0;
        }
    }

    internal override void Expire()
    {
    }

    internal override int WriteEntries(StateWriter writer, bool all, long now)
    {
        lock (Owner.Sync)
        {
            DropOldTombstones();
            var written = 0;
            foreach (var key in all ? [.. _slots.Keys] : (IEnumerable<TKey>)[.. _changed])
            {
                WriteEntry(writer, key, now, changed: _changed.Contains(key));
                written++;
            }
            _changed.Clear();
            return written;
        }
    }

    // Tombstones older than the time they're kept for go, as deletions in the log (Q596).
    private void DropOldTombstones()
    {
        if (_slots.Count == _live)
            return;
        var horizon = Horizon();
        foreach (var (key, slot) in _slots.ToList())
        {
            if (slot.Latest.Removed && slot.Latest.Stamp.Ms < horizon)
            {
                _slots.Remove(key);
                Bytes -= slot.Bytes;
                Mark(key);
            }
        }
    }

    // The clock in Unix milliseconds before which tombstones are forgotten.
    private long Horizon() => Owner.Time.GetUtcNow().ToUnixTimeMilliseconds() - (long)Owner.TombstonesKept.TotalMilliseconds;

    // [key, [rank, clock ms, clock count, daemon, removed, value or nothing], when written]; or [key, nothing, when]
    // once even its tombstone is gone.
    private void WriteEntry(StateWriter writer, TKey key, long now, bool changed)
    {
        writer.BeginEntry();
        StateCodec<TKey>.Write(writer, key);
        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, key);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot))
        {
            writer.WriteNull();
            writer.WriteInt64(now);
            writer.EndEntry();
            return;
        }
        var latest = slot.Latest;
        writer.StartList(6);
        writer.WriteInt64(latest.Rank);
        writer.WriteInt64(latest.Stamp.Ms);
        writer.WriteInt64(latest.Stamp.Count);
        writer.WriteString(latest.Replica);
        writer.WriteBoolean(latest.Removed);
        if (latest.Removed)
            writer.WriteNull();
        else
            StateCodec<TValue>.Write(writer, latest.Value!);
        writer.EndList();
        if (changed || slot.Written == 0)
            slot.Written = now;
        writer.WriteInt64(slot.Written);
        var bytes = writer.EndEntry();
        Bytes += bytes - slot.Bytes;
        slot.Bytes = bytes;
    }

    internal override void ReadEntry(StateReader reader) => Take(reader, merging: false);

    internal override void MergeEntry(StateReader reader) => Take(reader, merging: true);

    internal override void ForgetUnseen(IReadOnlySet<object> seen)
    {
        // After taking another daemon's whole state: what's older than a tombstone is kept, and isn't there, may have
        // been removed there and its tombstone forgotten since (Q596).
        lock (Owner.Sync)
        {
            var horizon = Horizon();
            foreach (var (key, slot) in _slots.ToList())
            {
                if (slot.Latest.Stamp.Ms >= horizon || seen.Contains(key is int number ? (long)number : key))
                    continue;
                _slots.Remove(key);
                Bytes -= slot.Bytes;
                if (!slot.Latest.Removed)
                    _live--;
                Mark(key);
                Merged?.Invoke(key);
            }
        }
    }

    private void Take(StateReader reader, bool merging)
    {
        reader.BeginEntry();
        var key = StateCodec<TKey>.Read(reader);
        if (reader.IsNull)
        {
            reader.Skip();
            reader.EndEntry();
            if (!merging)
            {
                lock (Owner.Sync)
                {
                    if (_slots.Remove(key, out var gone))
                    {
                        Bytes -= gone.Bytes;
                        if (!gone.Latest.Removed)
                            _live--;
                    }
                }
            }
            return;
        }
        var fields = reader.StartList();
        if (fields < 6)
            throw new FormatException("A latest value has too few fields.");
        var rank = reader.ReadInt64();
        var stamp = new HybridStamp(reader.ReadInt64(), reader.ReadInt32());
        var replica = reader.ReadString() ?? "";
        var removed = reader.ReadBoolean();
        TValue? value = default;
        if (removed || reader.IsNull)
        {
            removed = true;
            reader.Skip();
        }
        else
        {
            value = StateCodec<TValue>.Read(reader);
        }
        for (var f = 6; f < fields; f++)
            reader.Skip();
        reader.EndList();
        var written = reader.ReadInt64();
        var bytes = reader.EndEntry();
        var incoming = new LatestValue<TValue>(rank, stamp, replica, removed, value);
        Owner.Clock.Observe(stamp);
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out var existed);
            if (existed && !incoming.After(slot.Latest))
                return;
            if (!existed && merging && stamp.Ms < Horizon())
            {
                // Older than any tombstone kept: it may have been removed, and the tombstone forgotten (Q596).
                _slots.Remove(key);
                return;
            }
            var wasLive = existed && !slot.Latest.Removed;
            slot.Latest = incoming;
            _live += (removed ? 0 : 1) - (wasLive ? 1 : 0);
            if (!merging)
            {
                Bytes += bytes - slot.Bytes;
                slot.Bytes = bytes;
                slot.Written = Math.Max(slot.Written, written);
                return;
            }
            Mark(key);
        }
        if (merging)
            Merged?.Invoke(key);
    }

    private void Mark(TKey key)
    {
        if (!Tracking)
            return;
        _changed.Add(key);
        NoteChange();
    }

    private struct Slot
    {
        public LatestValue<TValue> Latest;
        public int Bytes;
        public long Written;
    }
}

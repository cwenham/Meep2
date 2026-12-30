using Meep2.SDK.Messages;

namespace Meep2.SDK.State;

/// <summary>
/// A container of a module's state that the store owns (Q410): a <see cref="StateMap{TKey, TValue}"/> or a
/// <see cref="StateValue{T}"/>. It knows which of its entries changed since the store last wrote it, and what each took
/// to write.
/// </summary>
public abstract class StateContainer
{
    private protected StateContainer(ModuleState owner, string name, StateOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Owner = owner;
        Name = name;
        Options = options;
        Tracking = owner.IsSaved;
    }

    /// <summary>Its name, unique within its module.</summary>
    public string Name { get; }

    /// <summary>What shapes its state (<see cref="StateOptions.Shape"/>).</summary>
    public string? Shape => Options.Shape;

    /// <summary>How many entries it holds.</summary>
    public abstract int Count { get; }

    /// <summary>
    /// What its entries took to write, as last written, messages included: a guide to what they hold in memory. Zero
    /// when the module's state isn't saved, as it's counted only as it's written (Q503).
    /// </summary>
    public long Bytes { get; internal set; }

    /// <summary>
    /// How many times the store has written changes to it, through restarts: one more with each frame that changes it.
    /// A change applied over another version is refused.
    /// </summary>
    public long Version { get; internal set; }

    /// <summary>Whether it was filled from saved state when it was opened.</summary>
    public bool IsRestored { get; internal set; }

    /// <summary>
    /// How sensitive what it holds may be, unmarked or above: as much as anything its module had taken when it was last
    /// written, kept through restarts, since an entry may be worked out from any of it (sensitivity.md, Q854, Q951).
    /// </summary>
    public Sensitivity Sensitivity { get; internal set; }

    /// <summary>
    /// Says that something this sensitive goes into it: for state that a pipeline's modules share
    /// (<see cref="ModuleState.Pipeline"/>), as the store can't tell which module an entry is from. For a module's own
    /// state the store knows.
    /// </summary>
    public void Holds(Sensitivity level)
    {
        if (level <= Sensitivity)
            return;
        lock (Owner.Sync)
            Sensitivity = SensitivityLevels.Highest(Sensitivity, level);
    }

    /// <summary>The module's state it belongs to.</summary>
    internal ModuleState Owner { get; }

    internal StateOptions Options { get; set; }

    /// <summary>Whether it keeps track of what changed, which it does only when the store saves it.</summary>
    internal bool Tracking { get; }

    /// <summary>Whether anything changed since the store last wrote it.</summary>
    internal abstract bool HasChanges { get; }

    /// <summary>The type of the values it holds, so the store can tell a container of another type with the same name.</summary>
    internal abstract Type ValueType { get; }

    /// <summary>
    /// Writes its changed entries, or all of them, each as <c>[key, value or nothing for a deletion, when written]</c>,
    /// and forgets what changed. Entries removed for their age are removed first.
    /// </summary>
    /// <param name="writer">Where to.</param>
    /// <param name="all">Whether to write every entry, for a snapshot, rather than those that changed.</param>
    /// <param name="now">When it's being written, in UTC ticks.</param>
    /// <returns>How many entries it wrote.</returns>
    internal abstract int WriteEntries(StateWriter writer, bool all, long now);

    /// <summary>Reads one saved entry into place, without counting it as a change.</summary>
    internal abstract void ReadEntry(StateReader reader);

    /// <summary>Removes every entry, as changes, so a saved store forgets them too.</summary>
    internal abstract void RemoveAll();

    /// <summary>Removes the entries not written for longer than <see cref="StateOptions.Ttl"/>, telling the module.</summary>
    internal abstract void Expire();

    /// <summary>Whether its entries merge with other daemons' (merging.md, Q588): counters and latest values do.</summary>
    public virtual bool Merges => false;

    /// <summary>What kind of container it is, for people: <c>map</c>, <c>value</c>, <c>counters</c> or <c>latest</c>.</summary>
    public virtual string Kind => "map";

    /// <summary>How many daemons have written to it, for one that merges.</summary>
    public virtual int Writers => 0;

    /// <summary>Its keys, as they are now, for reports.</summary>
    public IReadOnlyList<object> KeysNow()
    {
        lock (Owner.Sync)
            return [.. EntryKeys()];
    }

    // Its keys, under the module's state lock.
    private protected virtual IEnumerable<object> EntryKeys() => [];

    /// <summary>How many removals it holds as tombstones (Q596).</summary>
    public virtual int Tombstones => 0;

    /// <summary>Merges one entry another daemon wrote, counting it as a change if it changed anything.</summary>
    internal virtual void MergeEntry(StateReader reader) =>
        throw new NotSupportedException($"{Name} doesn't merge with other daemons' state.");

    /// <summary>After taking another daemon's whole state, which held <paramref name="seen"/>: forgets what's too old to have a tombstone there (Q596).</summary>
    internal virtual void ForgetUnseen(IReadOnlySet<object> seen)
    {
    }

    // Refuses keys state can't keep.
    private protected static void CheckKey(Type key)
    {
        if (key != typeof(string) && key != typeof(long) && key != typeof(int) && key != typeof(Guid))
            throw new NotSupportedException($"A state container's key is text, a whole number or a GUID, not {key.Name}.");
    }

    // Notes that something changed, telling the module's state the first time since it was last written.
    private protected void NoteChange()
    {
        if (!Owner.HasChanges)
            Owner.Changed();
    }
}

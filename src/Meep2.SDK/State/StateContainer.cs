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

    // Notes that something changed, telling the module's state the first time since it was last written.
    private protected void NoteChange()
    {
        if (!Owner.HasChanges)
            Owner.Changed();
    }
}

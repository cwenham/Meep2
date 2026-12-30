using Meep2.SDK.Messages;

namespace Meep2.SDK.Machines;

/// <summary>
/// Where one machine is, as its store keeps it: its state's chain, the substate each state that remembers was last in,
/// the model it was moved under, and how many moves it has made.
/// </summary>
/// <param name="Value">Its state's chain of names, as <c>radio:station2</c>.</param>
/// <param name="Remembered">
/// For each state that remembers (by its chain), the name of the substate it was last in (Q534). Only states that have
/// been left are in it.
/// </param>
/// <param name="Hash">The hash of the model it was last moved under (Q540).</param>
/// <param name="Version">How many moves it has made, from 1: what a move compares, so two can't both move it from one state (Q539).</param>
/// <param name="Changed">When it last moved, in UTC.</param>
/// <param name="Transition">The ID of its last move, which that move's actions carry.</param>
public sealed record MachineRecord(string Value, IReadOnlyDictionary<string, string> Remembered, string Hash, long Version, DateTime Changed, Guid Transition)
{
    /// <summary>
    /// How sensitive the messages that moved it were, at the most: its name is worked out from them, and where it is says
    /// something of them (sensitivity.md, Q854).
    /// </summary>
    public Sensitivity Sensitivity { get; init; }

    /// <summary>Nothing remembered.</summary>
    public static IReadOnlyDictionary<string, string> NoneRemembered { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>A machine of a model: the model's name and the machine's.</summary>
/// <param name="Model">The model's name.</param>
/// <param name="Name">The machine's name, such as a device's or an order's ID.</param>
public readonly record struct MachineKey(string Model, string Name)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Model} {Name}";
}

/// <summary>
/// A move to commit, if the machine is still where it was when the move was worked out: a compare-and-set (Q539).
/// </summary>
/// <param name="Key">The machine.</param>
/// <param name="FromVersion">The version it was at, 0 for one no move has reached yet.</param>
/// <param name="From">The state it was in, for messages; its version is what's compared.</param>
/// <param name="To">The state it moves to.</param>
/// <param name="Remembered">What its states remember after the move.</param>
/// <param name="Hash">The hash of the model the move was worked out under, which must be the one the store last heard the model has (Q540).</param>
/// <param name="Transition">The move's ID, which its actions carry.</param>
/// <param name="At">When it was worked out, in UTC.</param>
public sealed record MachineMove(MachineKey Key, long FromVersion, string From, string To, IReadOnlyDictionary<string, string> Remembered, string Hash, Guid Transition, DateTime At)
{
    /// <summary>How sensitive the message that makes it move is.</summary>
    public Sensitivity Sensitivity { get; init; }
}

/// <summary>What became of a move.</summary>
public enum MoveOutcome
{
    /// <summary>It was saved: emit its actions and its <c>State</c>.</summary>
    Committed,

    /// <summary>Another move got there first: work it out again from <see cref="MachineCommit.Now"/>.</summary>
    Moved,

    /// <summary>It was refused, for <see cref="MachineCommit.Why"/>, as for a model other than the one the store runs.</summary>
    Refused,
}

/// <summary>What became of a move, and where the machine is now.</summary>
/// <param name="Outcome">What became of it.</param>
/// <param name="Now">Where the machine is now: after the move, if it was committed; null for one never moved.</param>
/// <param name="Why">Why it was refused.</param>
public sealed record MachineCommit(MoveOutcome Outcome, MachineRecord? Now, string? Why = null);

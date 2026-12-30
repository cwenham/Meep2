using Meep2.SDK.Messages;

namespace Meep2.SDK.Machines;

/// <summary>
/// What became of one message for one machine, worked out and committed by whichever daemon ran it: this one, or the
/// group's leader, asked for it after this one's moves kept being found stale (change-check.md, Q558). It holds what's
/// needed to say so, not the messages: the daemon that got the message makes those from it, so the actions descend from
/// that message and their fields are worked out where it is.
/// </summary>
/// <param name="Kind">What became of it.</param>
/// <param name="Before">Where the machine was when it was worked out; null for one never moved.</param>
/// <param name="After">Where it is after a move; for <see cref="MachineOutcomeKind.Stayed"/>, where it is.</param>
/// <param name="Target">For a move, the state the message picked, as its chain, before settling into a substate.</param>
/// <param name="Named">For <see cref="MachineOutcomeKind.Invalid"/>, what the script picked, as written.</param>
/// <param name="Why">For <see cref="MachineOutcomeKind.Invalid"/> and <see cref="MachineOutcomeKind.Failed"/>, why, in words.</param>
public sealed record MachineOutcome(MachineOutcomeKind Kind, MachineRecord? Before, MachineRecord? After, string? Target = null, string? Named = null, string? Why = null)
{
    /// <summary>
    /// A move made first because the model was edited and no longer has the state the machine was in (Q540), with
    /// <see cref="Before"/> and <see cref="After"/> set; null if there was none.
    /// </summary>
    public MachineOutcome? Rehomed { get; init; }

    /// <summary>How sensitive the machine is, as far as it was looked at: what's said of it is as sensitive as that.</summary>
    public Sensitivity Sensitivity =>
        new[] { Before, After, Rehomed?.Before, Rehomed?.After }.Aggregate(Sensitivity.Unmarked, (highest, record) => SensitivityLevels.Highest(highest, record?.Sensitivity ?? Sensitivity.Unmarked));

    /// <summary>The machine moved from <paramref name="before"/> to <paramref name="after"/>, as the message picked <paramref name="target"/>.</summary>
    public static MachineOutcome Moved(MachineRecord? before, string target, MachineRecord after) => new(MachineOutcomeKind.Moved, before, after, target);

    /// <summary>No state picked a move, and the model ignores such messages (Q536).</summary>
    public static MachineOutcome Stayed(MachineRecord? record) => new(MachineOutcomeKind.Stayed, record, record);

    /// <summary>A script picked a state that doesn't exist, or one its state may not move to.</summary>
    public static MachineOutcome Invalid(MachineRecord? record, string named, string why) => new(MachineOutcomeKind.Invalid, record, record, Named: named, Why: why);

    /// <summary>It didn't move, for a reason that's an error: a message no state handles when the model says so, or an action that couldn't be worked out.</summary>
    public static MachineOutcome Failed(MachineRecord? record, string why) => new(MachineOutcomeKind.Failed, record, record, Why: why);

    /// <summary>Another move got there first: it must be worked out again.</summary>
    public static MachineOutcome Stale(MachineRecord? record) => new(MachineOutcomeKind.Stale, record, record);
}

/// <summary>What became of a message for a machine.</summary>
public enum MachineOutcomeKind
{
    /// <summary>It moved, and the move is saved.</summary>
    Moved = 1,

    /// <summary>Nothing picked a move, and the model says to carry on.</summary>
    Stayed = 2,

    /// <summary>A script picked a state it may not.</summary>
    Invalid = 3,

    /// <summary>It's an error, which <see cref="MachineOutcome.Why"/> says.</summary>
    Failed = 4,

    /// <summary>Another move got there first.</summary>
    Stale = 5,
}

/// <summary>
/// A store whose machines a Raft group's leader can move for this daemon: a move this daemon keeps losing to others is
/// handed to the leader, which works it out from the latest place and so can't lose (change-check.md, Q558).
/// </summary>
public interface IMachineLeader
{
    /// <summary>
    /// Tells the store a model this daemon runs, and the context its scripts run in, so that when this daemon leads it
    /// can move machines of that model for others.
    /// </summary>
    void Learn(MachineModel model, Modules.ModuleContext context);

    /// <summary>
    /// Asks the group's leader to work out the message's move and commit it: null if there's no group, or no leader, or
    /// the leader doesn't run this model, so the caller carries on as before.
    /// </summary>
    ValueTask<MachineOutcome?> AskLeaderAsync(MachineModel model, MachineKey key, Messages.Message message, CancellationToken cancellationToken);
}

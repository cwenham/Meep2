using Meep2.SDK.Messages;

namespace Meep2.SDK.Machines;

/// <summary>
/// The rules of a statechart, kept apart from where machines are stored and how messages come out: which state handles
/// a message (Q535), which states a move leaves and enters (Q537), which substate entering a state ends in (Q534), and
/// where a machine goes when its model is edited under it (Q540). Pure: the same inputs always give the same answer.
/// </summary>
public static class MachineEngine
{
    /// <summary>Where a machine of this model is: the state its record names, or the model's start for one never moved.</summary>
    /// <returns>The state, or null if the record names a state the model doesn't have (Q540).</returns>
    public static MachineState? StateOf(MachineModel model, MachineRecord? record)
    {
        ArgumentNullException.ThrowIfNull(model);
        return record is null ? model.Start : model.Find(record.Value);
    }

    /// <summary>
    /// Which move a message picks: the innermost state's moves, then its script, then its parent's, and so on to the
    /// machine itself (Q535). A condition that can't be worked out for the message doesn't match it.
    /// </summary>
    /// <param name="at">The state the machine is in.</param>
    /// <param name="message">The message.</param>
    /// <param name="script">Runs a state's script for the message: gives back the name of the state it picks, or null for none.</param>
    /// <exception cref="Exception">A script failed: nothing moves.</exception>
    public static MachineDecision Decide(MachineState at, Message message, Func<MachineState, Message, object?> script)
    {
        ArgumentNullException.ThrowIfNull(at);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(script);
        for (var level = at; level is not null; level = level.Parent)
        {
            foreach (var move in level.Moves)
            {
                if (Holds(move, message))
                    return MachineDecision.Picked(level, move.Target);
            }
            if (level.Script is null)
                continue;
            switch (script(level, message))
            {
                case null or false:
                    continue;
                case string { Length: 0 }:
                    continue;
                case string name:
                    if (level.Model.Resolve(name, out var why) is not { } target)
                        return MachineDecision.Invalid(level, name, why!);
                    if (!level.Allows(target))
                        return MachineDecision.Invalid(level, target.Chain, $"{level.Describe()} can't move to {target.Chain}{AllowedText(level)}.");
                    return MachineDecision.Picked(level, target);
                case var other:
                    return MachineDecision.Invalid(level, other.ToString() ?? "", $"{level.Model.Name}'s script on {LevelName(level)} returned {other.GetType().Name.ToLowerInvariant()}, not a state's name or nil.");
            }
        }
        return MachineDecision.None;
    }

    private static bool Holds(MachineOn move, Message message)
    {
        try
        {
            return move.When(message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static string AllowedText(MachineState level)
    {
        var allowed = level.Model.States.Where(level.Allows).Select(s => s.Chain).ToList();
        return allowed.Count == 0 ? ": it allows no moves its script picks; list them with a to line" : $": it may move to {string.Join(", ", allowed)}";
    }

    private static string LevelName(MachineState level) => level.Parent is null ? "the machine" : level.Chain;

    /// <summary>
    /// The states a move leaves and enters: up from <paramref name="from"/> to the nearest state the two have in common,
    /// then down to <paramref name="target"/> and into the substate it settles in (Q537). A move to a state that holds
    /// <paramref name="from"/>, itself included, leaves and enters that state too, so its actions run again.
    /// </summary>
    public static MachineTransition Move(MachineState from, MachineState target, IReadOnlyDictionary<string, string> remembered)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(remembered);
        var common = target.Contains(from) ? target.Parent! : CommonAncestor(from, target);

        var exited = new List<MachineState>();
        var memory = new Dictionary<string, string>(remembered, StringComparer.Ordinal);
        for (var at = from; !ReferenceEquals(at, common); at = at.Parent!)
        {
            exited.Add(at);
            if (at.Parent is { Parent: not null, Remember: true } parent)
                memory[parent.Chain] = at.Name;
        }

        var entered = new List<MachineState>();
        for (var at = target; !ReferenceEquals(at, common); at = at.Parent!)
            entered.Add(at);
        entered.Reverse();
        var leaf = target.Settle(memory);
        AddSettling(entered, target, leaf);
        return new MachineTransition(from, leaf, exited, entered, memory);
    }

    /// <summary>
    /// Where a machine goes when its model has been edited and no longer has the state it's in (Q540): the nearest
    /// state of its chain that still exists, settled into its substate, with what its states remember that no longer
    /// exists forgotten. Nothing is left; only the states below the one that still exists are entered.
    /// </summary>
    public static MachineTransition Rehome(MachineModel model, MachineRecord record)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(record);
        var memory = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (chain, child) in record.Remembered)
        {
            if (model.Find(chain) is { Remember: true } state && state.Children.Any(c => c.Name == child))
                memory[chain] = child;
        }

        var names = record.Value.Split(':');
        MachineState? kept = null;
        for (var length = names.Length; length > 0 && kept is null; length--)
            kept = model.Find(string.Join(':', names, 0, length));
        var entered = new List<MachineState>();
        if (kept is null)
        {
            var start = model.Start;
            entered.AddRange(start.Line());
            return new MachineTransition(start, start, [], entered, memory);
        }
        var leaf = kept.Settle(memory);
        AddSettling(entered, kept, leaf);
        return new MachineTransition(kept, leaf, [], entered, memory);
    }

    // The states between a state entered and the substate it settles in, outermost first.
    private static void AddSettling(List<MachineState> entered, MachineState target, MachineState leaf)
    {
        var below = new List<MachineState>();
        for (var at = leaf; !ReferenceEquals(at, target); at = at.Parent!)
            below.Add(at);
        below.Reverse();
        entered.AddRange(below);
    }

    private static MachineState CommonAncestor(MachineState a, MachineState b)
    {
        for (var at = a.Parent; at is not null; at = at.Parent)
        {
            if (at.Contains(b))
                return at;
        }
        throw new InvalidOperationException($"{a} and {b} aren't in one model.");
    }
}

/// <summary>Which move a message picks, if any.</summary>
/// <param name="Level">The state whose move or script picked it, or that picked a state it may not move to.</param>
/// <param name="Target">The state picked.</param>
/// <param name="Named">What was picked, as written, for an invalid pick.</param>
/// <param name="Why">Why the pick is invalid (Q536), or null.</param>
public sealed record MachineDecision(MachineState? Level, MachineState? Target, string? Named, string? Why)
{
    /// <summary>No state picked a move.</summary>
    public static MachineDecision None { get; } = new(null, null, null, null);

    /// <summary>A state picked a move.</summary>
    public static MachineDecision Picked(MachineState level, MachineState target) => new(level, target, target.Chain, null);

    /// <summary>A script picked a state that doesn't exist, or one its state may not move to.</summary>
    public static MachineDecision Invalid(MachineState level, string picked, string why) => new(level, null, picked, why);

    /// <summary>Whether a valid move was picked.</summary>
    public bool Moves => Target is not null;
}

/// <summary>A move worked out: the states it leaves and enters, and where it ends.</summary>
/// <param name="From">The state it leaves from.</param>
/// <param name="To">The state it ends in, which holds no others.</param>
/// <param name="Exited">The states it leaves, innermost first (Q538).</param>
/// <param name="Entered">The states it enters, outermost first (Q538).</param>
/// <param name="Remembered">What the machine's states remember after it.</param>
public sealed record MachineTransition(MachineState From, MachineState To, IReadOnlyList<MachineState> Exited, IReadOnlyList<MachineState> Entered, IReadOnlyDictionary<string, string> Remembered);

/// <summary>
/// What a state's script reads as <c>state</c>: where the machine is (Q424, scripts keep nothing of their own).
/// </summary>
/// <param name="Model">The model's name.</param>
/// <param name="Name">The machine's name.</param>
/// <param name="Value">Its state's chain, as <c>radio:station2</c>.</param>
/// <param name="Path">The chain's names, outermost first.</param>
/// <param name="Level">The chain of the state whose script is running; empty for the machine's own.</param>
public sealed record MachineNow(string Model, string Name, string Value, IReadOnlyList<string> Path, string Level);

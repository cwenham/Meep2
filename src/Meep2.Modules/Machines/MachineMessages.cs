using Meep2.SDK.Messages;

namespace Meep2.Modules.Machines;

/// <summary>
/// Where a machine is: what <c>Change</c> emits last for every message it takes, and <c>Check</c> for every message it
/// takes (change-check.md). For a machine in a substate, <see cref="Value"/> is the chain of names from the outermost,
/// joined by colons, as <c>radio:station2</c> (Q542).
/// </summary>
public sealed record State : Message
{
    /// <summary>The model's name, as <c>RadioCD</c>.</summary>
    public required string Model { get; init; }

    /// <summary>The machine's name, as a device's or an order's ID.</summary>
    public required string Name { get; init; }

    /// <summary>Its state's chain of names, as <c>radio:station2</c>.</summary>
    public required string Value { get; init; }

    /// <summary>The chain's names, outermost first: <c>["radio", "station2"]</c>.</summary>
    public IReadOnlyList<string> Path => Value.Split(':');

    /// <summary>
    /// Whether the message moved it: true if it did, false if it didn't; null from <c>Check</c> for a machine no move
    /// has reached, which is in its model's start (Q541).
    /// </summary>
    public bool? Changed { get; init; }

    /// <summary>Where it was before, when the message moved it; otherwise null.</summary>
    public string? From { get; init; }

    /// <summary>How many moves it has made.</summary>
    public long Moves { get; init; }

    /// <summary>When it last moved, in UTC; null for one that hasn't.</summary>
    public DateTime? Since { get; init; }

    /// <summary>The ID of its last move, which that move's actions carry; null for one that hasn't moved.</summary>
    public Guid? Transition { get; init; }

    /// <summary>
    /// Whether it's in <paramref name="state"/>, or in a state under it, by whole names (Q542): <c>In("radio")</c> is
    /// true for <c>radio:station2</c> and false for <c>radiohead</c>. A chain, as <c>In("radio:station2")</c>, works too.
    /// </summary>
    public bool In(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Value == state || (Value.StartsWith(state, StringComparison.Ordinal) && Value.Length > state.Length && Value[state.Length] == ':');
    }

    /// <inheritdoc/>
    public override string ToText() => Value;
}

/// <summary>
/// An action, emitted when a move enters or leaves a state that has one (Q546): <c>entry Tune frequency=88.1</c> gives
/// an <c>Action</c> named <c>Tune</c> with a field <c>frequency</c>, read as <c>msg.frequency</c>. Exits come first,
/// innermost first, then entries, outermost first, then the <c>State</c> (Q538). Its parent is the message that moved
/// the machine. Every action of one move carries its <see cref="Transition"/>, so whatever acts on them can tell a
/// second copy from a new one (Q539).
/// </summary>
public sealed record Action : Message, IHasDynamicMembers
{
    /// <summary>The action's name, as <c>Tune</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The model's name.</summary>
    public required string Model { get; init; }

    /// <summary>The machine's name.</summary>
    public required string Machine { get; init; }

    /// <summary>The chain of the state it's for, as <c>radio:station1</c>.</summary>
    public required string State { get; init; }

    /// <summary>Whether it's run on entering the state, or <c>false</c> on leaving it.</summary>
    public required bool Entry { get; init; }

    /// <summary><c>entry</c> or <c>exit</c>.</summary>
    public string Kind => Entry ? "entry" : "exit";

    /// <summary>The ID of the move it's part of.</summary>
    public required Guid Transition { get; init; }

    /// <summary>Its fields, as its line wrote them and the message filled them in.</summary>
    public required IReadOnlyDictionary<string, object?> Fields { get; init; }

    /// <inheritdoc/>
    public bool TryGetMember(string name, out object? value) => Fields.TryGetValue(name, out value);

    /// <inheritdoc/>
    public IEnumerable<string> MemberNames => Fields.Keys;
}

/// <summary>
/// The error <c>Change</c> emits when a state's script picks a state that doesn't exist, or one it may not move to
/// (Q536). The machine doesn't move, and nothing else comes out for the message.
/// </summary>
public sealed record InvalidTransition : ErrorMessage
{
    /// <summary>Makes one, with its description.</summary>
    public static InvalidTransition Of(string model, string name, string from, string picked, string why) => new()
    {
        Model = model,
        Name = name,
        From = from,
        Picked = picked,
        Error = $"{model} {name} can't move from {from} to {picked}: {why}",
    };

    /// <summary>The model's name.</summary>
    public required string Model { get; init; }

    /// <summary>The machine's name.</summary>
    public required string Name { get; init; }

    /// <summary>The state it's in, and stays in.</summary>
    public required string From { get; init; }

    /// <summary>What the script picked, as it gave it.</summary>
    public required string Picked { get; init; }
}

/// <summary>
/// Says a machine was in a state its model no longer has, after an edit, and has been moved to the nearest state that
/// still exists (Q540). A <c>State</c> follows it. No exit actions run, since the states it was in are gone.
/// </summary>
public sealed record ModelChanged : Message
{
    /// <summary>The model's name.</summary>
    public required string Model { get; init; }

    /// <summary>The machine's name.</summary>
    public required string Name { get; init; }

    /// <summary>The state it was in, which the model no longer has.</summary>
    public required string From { get; init; }

    /// <summary>The state it's in now.</summary>
    public required string To { get; init; }

    /// <inheritdoc/>
    public override string ToText() => $"{Model} {Name} was in {From}, which its model no longer has, and is now in {To}";
}

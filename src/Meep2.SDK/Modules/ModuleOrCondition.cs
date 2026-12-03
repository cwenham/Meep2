using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// A parameter that picks out some messages, either by the module they came from or by a condition, as Expect's
/// <c>after</c> does: <c>after=Orders</c> or <c>after=msg.Body.Type == "order"</c>. A bare name is a module's, found by
/// its <c>as</c> name and checked when the pipeline loads; anything else is a condition. Unlike a
/// <see cref="ModuleReference"/>, naming a module here doesn't connect it to this one.
/// </summary>
public sealed class ModuleOrCondition
{
    private ModuleOrCondition(string? module, Computed<bool>? condition)
    {
        Module = module;
        Condition = condition;
    }

    /// <summary>The module's name, or null for a condition.</summary>
    public string? Module { get; }

    /// <summary>The condition, or null for a module's name.</summary>
    public Computed<bool>? Condition { get; }

    /// <summary>Picks out the messages a module emitted, and those descended from them.</summary>
    public static ModuleOrCondition Named(string module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        return new(module, null);
    }

    /// <summary>Picks out the messages a condition is true for.</summary>
    public static ModuleOrCondition When(Computed<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new(null, condition);
    }

    /// <summary>
    /// Whether a message is one of those picked out: for a module, emitted by it or descended from a message it emitted.
    /// A filter, such as Where, passes on the message it was given, so a filter's name picks out nothing of its own.
    /// </summary>
    /// <exception cref="EvaluationException">The condition couldn't be worked out for this message.</exception>
    public bool Matches(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Condition is { } condition)
            return condition.Evaluate(message);
        return message.EmittedBy?.IsCalled(Module!) == true || message.Fam[Module!] is not null;
    }

    /// <summary>The module's name, or that it's a condition.</summary>
    public override string ToString() => Module ?? "a condition";
}

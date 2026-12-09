using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules.Machines;

/// <summary>
/// Says where a state machine is, for each message: in Meeplang, <c>Check RadioCD name=msg.Device</c> (change-check.md).
/// It emits the same <see cref="State"/> as <c>Change</c>, with the same value, and never actions. A machine no move has
/// reached is in its model's start, with <c>Changed</c> unset (Q541).
/// </summary>
/// <remarks>
/// It reads this daemon's own copy. In a Raft group, that can be a commit behind the leader's.
/// </remarks>
[Verb("Check")]
[Emits(typeof(State))]
public sealed class Check(CheckParameters parameters) : AInflection<Message>
{
    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return ValueTask.CompletedTask;
        }
        try
        {
            var model = parameters.Model.For(message);
            var name = parameters.Name.Evaluate(message) ?? throw new EvaluationException($"{parameters.Name} gave no machine's name.");
            var key = new MachineKey(model.Name, name);
            var record = context.Machines.Read(key);
            var state = Change.StateOf(model, key, record, model.Start, changed: record is null ? null : false);
            context.Emit(state);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="Check"/>.</summary>
public sealed record CheckParameters
{
    /// <summary>The model: a <c>machine</c> block's name, or worked out from the message.</summary>
    [Positional]
    public required MachineChoice Model { get; init; }

    /// <summary>Which machine of the model.</summary>
    public required Computed<string> Name { get; init; }
}

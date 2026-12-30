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
/// It reads this daemon's own copy, which in a Raft group can be a commit behind the leader's. With
/// <c>consistency=leader</c>, it sees every move committed before the message came, by asking the leader to confirm
/// where its log is, at the cost of a round trip (Q560).
/// </remarks>
[Verb("Check")]
[Emits(typeof(State))]
public sealed class Check(CheckParameters parameters) : AInflection<Message>
{
    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return;
        }
        MachineModel model;
        MachineKey key;
        try
        {
            model = parameters.Model.For(message);
            var name = parameters.Name.Evaluate(message) ?? throw new EvaluationException($"{parameters.Name} gave no machine's name.");
            key = new MachineKey(model.Name, name);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        MachineRecord? record;
        try
        {
            record = parameters.Consistency == CheckConsistency.Leader
                ? await context.Machines.ReadLatestAsync(key, cancellationToken).ConfigureAwait(false)
                : context.Machines.Read(key);
        }
        catch (MachineStoreException exception)
        {
            context.EmitError($"{key} couldn't be checked: {exception.Message}", exception);
            return;
        }
        // Where it is came of every message that moved it.
        context.Taken(record?.Sensitivity ?? Sensitivity.Unmarked);
        context.Emit(MachineMover.StateOf(model, key, record, model.Start, changed: record is null ? null : false));
    }
}

/// <summary>How up to date a <see cref="Check"/> must be.</summary>
public enum CheckConsistency
{
    /// <summary>This daemon's own copy: in a Raft group, perhaps a commit behind.</summary>
    Local,

    /// <summary>Every move committed before the message came, as the leader confirms (Q560).</summary>
    Leader,
}

/// <summary>Parameters for <see cref="Check"/>.</summary>
public sealed record CheckParameters
{
    /// <summary>The model: a <c>machine</c> block's name, or worked out from the message.</summary>
    [Positional]
    public required MachineChoice Model { get; init; }

    /// <summary>Which machine of the model.</summary>
    public required Computed<string> Name { get; init; }

    /// <summary>
    /// <c>local</c>, the default, reads this daemon's copy; <c>leader</c> sees every move committed before the message
    /// came, at the cost of a round trip to the group's leader (Q560).
    /// </summary>
    public CheckConsistency Consistency { get; init; } = CheckConsistency.Local;
}

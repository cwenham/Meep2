using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules.Machines;

/// <summary>
/// Moves a state machine for each message, by its model's rules, and emits where it is: in Meeplang,
/// <c>Change RadioCD name=msg.Device</c>, with <c>machine RadioCD</c> written above or below the pipeline, or included
/// (change-check.md).
/// </summary>
/// <remarks>
/// <para>
/// The message is offered to the state the machine is in, then to the states that hold it, outermost last (Q535): the
/// first whose <c>on</c> line matches it, or whose script picks a state, moves the machine. The move leaves states up to
/// the nearest the two have in common and enters down to the target, into its <c>start</c> substate, or the one it
/// remembers (Q534, Q537).
/// </para>
/// <para>
/// The move is saved first, as a compare-and-set: only if the machine hasn't moved meanwhile, as another pipeline or
/// another daemon of a Raft group may have moved it (Q539). If it has, the message is worked out again from where it is
/// now. Once saved, the exit actions come out, innermost first, then the entry actions, outermost first, then the
/// <see cref="State"/> (Q538). If an action's fields can't be worked out for the message, nothing comes out but an
/// error, and the machine doesn't move.
/// </para>
/// <para>
/// A message no state picks a move for gives a <see cref="State"/> with <c>Changed</c> false (Q536), or an error if the
/// model says <c>unhandled error</c>. A script that picks a state that doesn't exist, or one its state may not move to,
/// gives an <see cref="InvalidTransition"/>. Errors pass through.
/// </para>
/// </remarks>
[Verb("Change")]
[Emits(typeof(State))]
[Emits(typeof(Action))]
[Emits(typeof(ModelChanged))]
[Emits(typeof(InvalidTransition))]
public sealed class Change(ChangeParameters parameters) : AInflection<Message>, IHasExit<ChangeParameters>
{
    /// <summary>The machines' store, which remembers what the message did to the machine it names (sensitivity.md, Q854).</summary>
    public static Exit ExitWith(ChangeParameters parameters, bool forErrors) => forErrors ? Exit.None : Exit.State;

    /// <summary>How many times a move is worked out again when others keep moving the machine first.</summary>
    public const int MaxTries = 10;

    /// <summary>
    /// How many of a daemon's own tries may be found stale before it asks its group's leader to make the move instead
    /// (Q558).
    /// </summary>
    public const int AskLeaderAfter = 2;

    // The models this module has told its store it runs, by hash, so it says so once (Q540).
    private readonly HashSet<string> _declared = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return;
        }
        context.DemandClear(message, Exit.State);

        MachineModel model;
        string name;
        try
        {
            model = parameters.Model.For(message);
            name = parameters.Name.Evaluate(message) ?? throw new EvaluationException($"{parameters.Name} gave no machine's name.");
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }

        var store = context.Machines;
        var key = new MachineKey(model.Name, name);
        try
        {
            await DeclareAsync(store, model, context, cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; attempt < MaxTries; attempt++)
            {
                // After a few stale tries, the leader works it out from the latest place, where it can't lose (Q558);
                // a store with no leader, or a leader that doesn't run this model, leaves it to this daemon.
                MachineOutcome? outcome = null;
                if (attempt >= AskLeaderAfter && store is IMachineLeader leader)
                    outcome = await leader.AskLeaderAsync(model, key, message, cancellationToken).ConfigureAwait(false);
                outcome ??= await MachineMover.TryAsync(store, model, key, message, context, context.Time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
                // Where the machine is came of every message that moved it, so what's said of it is as sensitive as they were.
                context.Taken(outcome.Sensitivity);
                foreach (var emitted in MachineMover.Messages(model, key, outcome, message))
                    context.Emit(emitted);
                if (outcome.Kind != MachineOutcomeKind.Stale)
                    return;
                // Another daemon moved it first: wait a little, longer each time, so they don't collide again.
                await Task.Delay(MachineMover.BackOff(attempt), context.Time, cancellationToken).ConfigureAwait(false);
            }
            context.EmitError($"{model.Name} {name} kept being moved by others before this message's move could be saved; it was tried {MaxTries} times.");
        }
        catch (MachineStoreException exception)
        {
            context.EmitError($"{model.Name} {name} couldn't be moved: {exception.Message}", exception);
        }
    }

    // Tells the store which model this name means, once for each model this module runs, if it doesn't know already,
    // and a store whose leader can move machines for it which model and context its scripts run in.
    private async ValueTask DeclareAsync(IMachineStore store, MachineModel model, ModuleContext context, CancellationToken cancellationToken)
    {
        if (_declared.Contains(model.Hash))
            return;
        if (store.Declared(model.Name)?.Hash != model.Hash)
            await store.DeclareAsync(model.Name, model.Hash, By(context), cancellationToken).ConfigureAwait(false);
        (store as IMachineLeader)?.Learn(model, context);
        _declared.Add(model.Hash);
    }

    private static string By(ModuleContext context) => context.HostId is { } host ? $"{context.PipelineName} on {host}" : context.PipelineName;
}

/// <summary>Parameters for <see cref="Change"/>.</summary>
public sealed record ChangeParameters
{
    /// <summary>The model: a <c>machine</c> block's name, or worked out from the message.</summary>
    [Positional]
    public required MachineChoice Model { get; init; }

    /// <summary>Which machine of the model: a device's or an order's ID, usually from the message.</summary>
    public required Computed<string> Name { get; init; }
}

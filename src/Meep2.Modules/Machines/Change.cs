using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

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
public sealed class Change(ChangeParameters parameters) : AInflection<Message>
{
    /// <summary>How many times a move is worked out again when others keep moving the machine first.</summary>
    public const int MaxTries = 10;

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
                switch (await TryAsync(store, model, key, message, context, cancellationToken).ConfigureAwait(false))
                {
                    case Tried.Done:
                        return;
                    case Tried.Again:
                        // Another daemon moved it first: wait a little, longer each time, so one further from the
                        // leader gets a turn between the moves of one nearer (change-check.md, Q558).
                        await Task.Delay(BackOff(attempt), context.Time, cancellationToken).ConfigureAwait(false);
                        continue;
                }
            }
            context.EmitError($"{model.Name} {name} kept being moved by others before this message's move could be saved; it was tried {MaxTries} times.");
        }
        catch (MachineStoreException exception)
        {
            context.EmitError($"{model.Name} {name} couldn't be moved: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// How long to wait before the next try, after a number of tries found the machine moved: doubling from 2 ms to at
    /// most half a second, each a random time between half that and all of it, so two daemons that collided don't again.
    /// </summary>
    public static TimeSpan BackOff(int tries)
    {
        var most = Math.Min(500, 2 << Math.Min(tries, 10));
        return TimeSpan.FromMilliseconds(Random.Shared.Next(most / 2, most + 1));
    }

    private enum Tried
    {
        Done,
        Again,
    }

    // Tells the store which model this name means, once for each model this module runs, if it doesn't know already.
    private async ValueTask DeclareAsync(IMachineStore store, MachineModel model, ModuleContext context, CancellationToken cancellationToken)
    {
        if (_declared.Contains(model.Hash))
            return;
        if (store.Declared(model.Name)?.Hash != model.Hash)
            await store.DeclareAsync(model.Name, model.Hash, By(context), cancellationToken).ConfigureAwait(false);
        _declared.Add(model.Hash);
    }

    private static string By(ModuleContext context) => context.HostId is { } host ? $"{context.PipelineName} on {host}" : context.PipelineName;

    // Works out the message's move from where the machine is now, and tries to save it.
    private async ValueTask<Tried> TryAsync(IMachineStore store, MachineModel model, MachineKey key, Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var record = store.Read(key);
        var at = MachineEngine.StateOf(model, record);
        if (at is null)
        {
            // The model was edited, and no longer has the state the machine is in (Q540).
            var moved = await RehomeAsync(store, model, key, record!, message, context, cancellationToken).ConfigureAwait(false);
            if (moved is null)
                return Tried.Again;
            record = moved;
            at = model.Find(record.Value)!;
        }

        var decision = MachineEngine.Decide(at, message, (level, msg) =>
            level.Script!.Run(msg, context, new MachineNow(model.Name, key.Name, at.Chain, at.Chain.Split(':'), level.Chain)));
        if (!decision.Moves)
        {
            if (decision.Why is { } why)
                context.Emit(new InvalidTransition(model.Name, key.Name, at.Chain, decision.Named!, why));
            else if (model.Unhandled == Unhandled.Error)
                context.EmitError($"Nothing in {model.Name} {key.Name}, in {at.Chain}, handles this message.");
            else
                context.Emit(StateOf(model, key, record, at, changed: false));
            return Tried.Done;
        }

        var transition = MachineEngine.Move(at, decision.Target!, record?.Remembered ?? MachineRecord.NoneRemembered);
        var id = Guid.CreateVersion7();
        List<Action> actions;
        try
        {
            actions = Actions(model, key, transition, id, message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError($"{model.Name} {key.Name} didn't move from {at.Chain} to {transition.To.Chain}: {exception.Message}", exception);
            return Tried.Done;
        }

        var move = new MachineMove(key, record?.Version ?? 0, at.Chain, transition.To.Chain, transition.Remembered, model.Hash, id, context.Time.GetUtcNow().UtcDateTime);
        var commit = await store.MoveAsync(move, cancellationToken).ConfigureAwait(false);
        switch (commit.Outcome)
        {
            case MoveOutcome.Moved:
                return Tried.Again;
            case MoveOutcome.Refused:
                context.EmitError($"{model.Name} {key.Name} didn't move from {at.Chain} to {transition.To.Chain}: {commit.Why}.");
                return Tried.Done;
        }
        foreach (var action in actions)
            context.Emit(action);
        context.Emit(StateOf(model, key, commit.Now, transition.To, changed: true) with { From = at.Chain });
        return Tried.Done;
    }

    // Moves a machine whose state its model no longer has to the nearest that still exists, and says so: the record
    // after, or null if another move got there first.
    private static async ValueTask<MachineRecord?> RehomeAsync(IMachineStore store, MachineModel model, MachineKey key, MachineRecord record, Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var transition = MachineEngine.Rehome(model, record);
        var id = Guid.CreateVersion7();
        var actions = Actions(model, key, transition, id, message);
        var move = new MachineMove(key, record.Version, record.Value, transition.To.Chain, transition.Remembered, model.Hash, id, context.Time.GetUtcNow().UtcDateTime);
        var commit = await store.MoveAsync(move, cancellationToken).ConfigureAwait(false);
        switch (commit.Outcome)
        {
            case MoveOutcome.Moved:
                return null;
            case MoveOutcome.Refused:
                throw new MachineStoreException($"it's in {record.Value}, which {model.Name} no longer has, and couldn't be moved from there: {commit.Why}");
        }
        context.Emit(new ModelChanged { Model = model.Name, Name = key.Name, From = record.Value, To = transition.To.Chain });
        foreach (var action in actions)
            context.Emit(action);
        context.Emit(StateOf(model, key, commit.Now, transition.To, changed: true) with { From = record.Value });
        return commit.Now;
    }

    // A move's actions: exits innermost first, then entries outermost first (Q538), each worked out for the message.
    private static List<Action> Actions(MachineModel model, MachineKey key, MachineTransition transition, Guid id, Message message)
    {
        var actions = new List<Action>();
        foreach (var state in transition.Exited)
        {
            foreach (var action in state.Exit)
                actions.Add(Make(model, key, state, action, entry: false, id, message));
        }
        foreach (var state in transition.Entered)
        {
            foreach (var action in state.Entry)
                actions.Add(Make(model, key, state, action, entry: true, id, message));
        }
        return actions;
    }

    private static Action Make(MachineModel model, MachineKey key, MachineState state, MachineAction action, bool entry, Guid id, Message message)
    {
        var fields = new Dictionary<string, object?>(action.Fields.Count, StringComparer.Ordinal);
        foreach (var (field, value) in action.Fields)
        {
            try
            {
                fields[field] = value.Evaluate(message);
            }
            catch (EvaluationException exception)
            {
                throw new EvaluationException($"{(entry ? "entry" : "exit")} {action.Name}'s {field} on {state.Chain}: {exception.Message}", exception);
            }
        }
        return new Action { Name = action.Name, Model = model.Name, Machine = key.Name, State = state.Chain, Entry = entry, Transition = id, Fields = fields };
    }

    /// <summary>The <see cref="State"/> for a machine, as a record has it, or at a model's start for one never moved.</summary>
    internal static State StateOf(MachineModel model, MachineKey key, MachineRecord? record, MachineState at, bool? changed) => new()
    {
        Model = model.Name,
        Name = key.Name,
        Value = record?.Value ?? at.Chain,
        Changed = changed,
        Moves = record?.Version ?? 0,
        Since = record?.Changed,
        Transition = record?.Transition,
    };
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

using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules.Machines;

/// <summary>
/// Moves a machine for a message, and says what came of it: what <c>Change</c> does, kept apart from emitting, so a Raft
/// group's leader can do it for another daemon (change-check.md, Q558). <see cref="TryAsync"/> works a move out from
/// where the store has the machine and commits it as a compare-and-set; <see cref="Messages"/> makes what the daemon
/// that got the message emits from the outcome, wherever it was worked out.
/// </summary>
public static class MachineMover
{
    /// <summary>
    /// Works out the message's move from where the store has the machine now, and commits it if the machine hasn't
    /// moved meanwhile: <see cref="MachineOutcomeKind.Stale"/> if it has. A machine in a state its model no longer has
    /// is moved to the nearest that's still there first (Q540), which the outcome's <see cref="MachineOutcome.Rehomed"/>
    /// says, even when the move after it is stale.
    /// </summary>
    /// <param name="store">Where the machine is kept.</param>
    /// <param name="model">The model, which the store must run (Q550).</param>
    /// <param name="key">The machine.</param>
    /// <param name="message">The message.</param>
    /// <param name="context">The context scripts run in, or null for one outside a pipeline, whose scripts can only compute.</param>
    /// <param name="now">When the move is made, in UTC.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="MachineStoreException">The store couldn't be reached or couldn't save.</exception>
    public static async ValueTask<MachineOutcome> TryAsync(IMachineStore store, MachineModel model, MachineKey key, Message message, ModuleContext? context, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(message);
        var record = store.Read(key);
        MachineOutcome? rehomed = null;
        var at = MachineEngine.StateOf(model, record);
        if (at is null)
        {
            // The model was edited, and no longer has the state the machine is in (Q540).
            var transition = MachineEngine.Rehome(model, record!);
            var id = Guid.CreateVersion7();
            try
            {
                Actions(model, key, transition, id, message);
            }
            catch (EvaluationException exception)
            {
                return MachineOutcome.Failed(record, $"{model.Name} {key.Name} is in {record!.Value}, which {model.Name} no longer has, and couldn't be moved to {transition.To.Chain}: {exception.Message}");
            }
            var commit = await store.MoveAsync(new MachineMove(key, record!.Version, record.Value, transition.To.Chain, transition.Remembered, model.Hash, id, now) { Sensitivity = message.Sensitivity }, cancellationToken).ConfigureAwait(false);
            switch (commit.Outcome)
            {
                case MoveOutcome.Moved:
                    return MachineOutcome.Stale(commit.Now);
                case MoveOutcome.Refused:
                    throw new MachineStoreException($"it's in {record.Value}, which {model.Name} no longer has, and couldn't be moved from there: {commit.Why}");
            }
            rehomed = MachineOutcome.Moved(record, transition.To.Chain, commit.Now!);
            record = commit.Now;
            at = model.Find(record!.Value)!;
        }

        var level = at;
        var decision = MachineEngine.Decide(at, message, (state, msg) =>
            state.Script!.Run(msg, context, new MachineNow(model.Name, key.Name, level.Chain, level.Chain.Split(':'), state.Chain)));
        if (!decision.Moves)
        {
            var stayed = decision.Why is { } why
                ? MachineOutcome.Invalid(record, decision.Named!, why)
                : model.Unhandled == Unhandled.Error
                    ? MachineOutcome.Failed(record, $"Nothing in {model.Name} {key.Name}, in {at.Chain}, handles this message.")
                    : MachineOutcome.Stayed(record);
            return stayed with { Rehomed = rehomed };
        }

        var move = MachineEngine.Move(at, decision.Target!, record?.Remembered ?? MachineRecord.NoneRemembered);
        var transitionId = Guid.CreateVersion7();
        try
        {
            // Worked out now only to find an action that can't be, so the machine doesn't move (Q538).
            Actions(model, key, move, transitionId, message);
        }
        catch (EvaluationException exception)
        {
            return MachineOutcome.Failed(record, $"{model.Name} {key.Name} didn't move from {at.Chain} to {move.To.Chain}: {exception.Message}") with { Rehomed = rehomed };
        }

        var moved = await store.MoveAsync(new MachineMove(key, record?.Version ?? 0, at.Chain, move.To.Chain, move.Remembered, model.Hash, transitionId, now) { Sensitivity = message.Sensitivity }, cancellationToken).ConfigureAwait(false);
        return moved.Outcome switch
        {
            MoveOutcome.Moved => MachineOutcome.Stale(moved.Now) with { Rehomed = rehomed },
            MoveOutcome.Refused => MachineOutcome.Failed(record, $"{model.Name} {key.Name} didn't move from {at.Chain} to {move.To.Chain}: {moved.Why}.") with { Rehomed = rehomed },
            _ => MachineOutcome.Moved(record, decision.Target!.Chain, moved.Now!) with { Rehomed = rehomed },
        };
    }

    /// <summary>
    /// Tries until a try isn't stale, or <paramref name="tries"/> have been, waiting <see cref="BackOff"/> between them:
    /// as a leader does for another daemon. A move made first because the model was edited is kept in the outcome.
    /// </summary>
    /// <exception cref="MachineStoreException">The store couldn't be reached or couldn't save.</exception>
    public static async ValueTask<MachineOutcome> MoveAsync(IMachineStore store, MachineModel model, MachineKey key, Message message, ModuleContext? context, TimeProvider time, int tries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(time);
        MachineOutcome? rehomed = null;
        MachineOutcome outcome = MachineOutcome.Stale(null);
        for (var attempt = 0; attempt < tries; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(BackOff(attempt - 1), time, cancellationToken).ConfigureAwait(false);
            outcome = await TryAsync(store, model, key, message, context, time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
            rehomed ??= outcome.Rehomed;
            if (outcome.Kind != MachineOutcomeKind.Stale)
                break;
        }
        return outcome with { Rehomed = rehomed };
    }

    /// <summary>
    /// How long to wait before the next try, after a number of tries found the machine moved: doubling from 2 ms to at
    /// most half a second, each a random time between half that and all of it, so two daemons that collided don't again.
    /// </summary>
    public static TimeSpan BackOff(int tries)
    {
        var most = Math.Min(500, 2 << Math.Min(Math.Max(tries, 0), 10));
        return TimeSpan.FromMilliseconds(Random.Shared.Next(most / 2, most + 1));
    }

    /// <summary>
    /// What to emit for an outcome, in order (Q538): for a move made because the model was edited, a
    /// <see cref="ModelChanged"/>, its entry actions and its <see cref="State"/>; then for a move, its exit actions,
    /// innermost first, its entry actions, outermost first, and its <see cref="State"/>; for no move, the
    /// <see cref="State"/> unchanged; and errors as errors. A stale outcome gives nothing of its own.
    /// </summary>
    /// <remarks>
    /// The actions are made here from the outcome, wherever it was worked out, so their fields are worked out for the
    /// message on the daemon that got it, and they descend from it.
    /// </remarks>
    public static IReadOnlyList<Message> Messages(MachineModel model, MachineKey key, MachineOutcome outcome, Message message)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(message);
        var messages = new List<Message>();
        if (outcome.Rehomed is { Before: { } gone, After: { } home })
        {
            var transition = MachineEngine.Rehome(model, gone);
            messages.Add(new ModelChanged { Model = model.Name, Name = key.Name, From = gone.Value, To = transition.To.Chain });
            if (!TryAdd(messages, model, key, transition, home.Transition, message, $"{model.Name} {key.Name} was moved to {transition.To.Chain}, but"))
                return messages;
            messages.Add(StateOf(model, key, home, transition.To, changed: true) with { From = gone.Value });
        }

        switch (outcome.Kind)
        {
            case MachineOutcomeKind.Moved:
                var at = MachineEngine.StateOf(model, outcome.Before);
                var target = model.Find(outcome.Target ?? "");
                if (at is null || target is null || outcome.After is not { } after)
                {
                    messages.Add(new ErrorMessage { Error = $"{model.Name} {key.Name} was moved to {outcome.After?.Value}, but this daemon's {model.Name} doesn't have the states it was moved between." });
                    break;
                }
                var move = MachineEngine.Move(at, target, outcome.Before?.Remembered ?? MachineRecord.NoneRemembered);
                if (!TryAdd(messages, model, key, move, after.Transition, message, $"{model.Name} {key.Name} moved from {at.Chain} to {move.To.Chain}, but"))
                    break;
                messages.Add(StateOf(model, key, after, model.Find(after.Value) ?? move.To, changed: true) with { From = at.Chain });
                break;
            case MachineOutcomeKind.Stayed:
                var here = MachineEngine.StateOf(model, outcome.Before) ?? model.Start;
                messages.Add(StateOf(model, key, outcome.Before, here, changed: false));
                break;
            case MachineOutcomeKind.Invalid:
                var from = MachineEngine.StateOf(model, outcome.Before)?.Chain ?? outcome.Before?.Value ?? model.Start.Chain;
                messages.Add(InvalidTransition.Of(model.Name, key.Name, from, outcome.Named ?? "", outcome.Why ?? ""));
                break;
            case MachineOutcomeKind.Failed:
                messages.Add(new ErrorMessage { Error = outcome.Why ?? $"{model.Name} {key.Name} didn't move." });
                break;
        }
        return messages;
    }

    // Adds a move's actions; if one can't be worked out, an error instead, and false.
    private static bool TryAdd(List<Message> messages, MachineModel model, MachineKey key, MachineTransition transition, Guid id, Message message, string lead)
    {
        try
        {
            messages.AddRange(Actions(model, key, transition, id, message));
            return true;
        }
        catch (EvaluationException exception)
        {
            messages.Add(new ErrorMessage { Error = $"{lead} its actions couldn't be worked out here: {exception.Message}", Exception = exception });
            return false;
        }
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
    public static State StateOf(MachineModel model, MachineKey key, MachineRecord? record, MachineState at, bool? changed)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(at);
        return new State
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
}

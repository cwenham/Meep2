using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Tells the queue a message came from that the pipeline won't take it: a negative acknowledgement, for a message the
/// pipeline decides against without anything having failed. In Meeplang: <c>Reject</c>, in the branch that decides,
/// to give it up (to a dead-letter queue, if the queue has one), or <c>Reject requeue=true delay=30s</c> to have it
/// delivered again later (acknowledgements.md, Q691).
/// </summary>
/// <remarks>
/// <para>
/// It settles the same leases <see cref="Ack"/> does, and is <c>Ack reject=true</c> with room for its own parameters.
/// <c>delay=</c> holds the message for that long before rejecting it, so a message requeued because it can't be dealt
/// with yet isn't delivered again at once, in a loop that uses up the queue's delivery limit; while it's held it takes
/// up one of the messages the source may have in flight, which slows the consumer down too. When the pipeline finishes
/// or stops, messages still held are rejected at once.
/// </para>
/// <para>
/// It then passes the message on, so what comes after it can record it. A rejection here isn't an error. A message is
/// settled once, by whichever Ack or Reject reaches it first, and every branch gets every message, so put a <c>Where</c>
/// above Reject that keeps its messages out of the branch that acknowledges.
/// </para>
/// </remarks>
[Verb("Reject")]
[EmitsInput]
public sealed class Reject(RejectParameters parameters) : AInflection<Message>, IHasExit<RejectParameters>
{
    /// <summary>
    /// The queue, if <c>reason=</c> tells it something worked out from the message; without one it's told of an error as
    /// Ack does.
    /// </summary>
    public static Exit ExitWith(RejectParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Reason is { } reason
            ? reason.ReadsMessage ? Exit.Somewhere(encrypted: true) : Exit.None
            : forErrors ? Exit.Somewhere(encrypted: true) with { MayBeNone = true } : Exit.None;
    }

    // The messages being held for delay=, with when each is due. Guarded by locking it.
    private readonly List<Held> _held = [];

    private sealed record Held(Message Message, IReadOnlyList<IAckLease> Leases, Verdict Verdict, DateTimeOffset Due);

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var leases = Verdict.LeasesOf(message, context, "Reject");
        if (leases.Count == 0)
            return;

        Verdict verdict;
        try
        {
            var reason = parameters.Reason?.Evaluate(message);
            if (reason is not null && ExitWith(parameters, message is ErrorMessage).Kind != ExitKind.None)
            {
                foreach (var lease in leases)
                    context.DemandClear(message, lease.Exit);
            }
            verdict = new Verdict(true, parameters.Requeue?.Evaluate(message) ?? false, reason ?? Verdict.ErrorIn(message, leases, context));
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }

        if (parameters.Delay is not { } delay || delay <= TimeSpan.Zero)
        {
            await verdict.ApplyAsync(message, leases, context, cancellationToken).ConfigureAwait(false);
            return;
        }
        context.Keep(message);
        lock (_held)
        {
            _held.Add(new Held(message, leases, verdict, context.Time.GetUtcNow() + delay));
            WakeUp(context);
        }
    }

    // Asks for a flush when the soonest held message is due. A request replaces the last, so it's made under the lock.
    private void WakeUp(ModuleContext context)
    {
        if (_held.Count == 0)
            return;
        var wait = _held.Min(h => h.Due) - context.Time.GetUtcNow();
        context.FlushAfter(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override async ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        List<Held> due;
        lock (_held)
        {
            var now = context.Time.GetUtcNow();
            due = [.. _held.Where(h => h.Due <= now || context.Finishing)];
            _held.RemoveAll(due.Contains);
            WakeUp(context);
        }
        foreach (var held in due)
            await held.Verdict.ApplyAsync(held.Message, held.Leases, context, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Parameters for <see cref="Reject"/>.</summary>
public sealed record RejectParameters
{
    /// <summary>
    /// Whether the message is delivered again rather than given up on. False unless given, so a plain <c>Reject</c>
    /// sends it to the queue's dead-letter queue, if it has one. Give <c>delay=</c> with it, or the message comes
    /// straight back.
    /// </summary>
    public Computed<bool>? Requeue { get; init; }

    /// <summary>
    /// How long to hold the message before rejecting it, so a requeued one isn't delivered again at once. None unless
    /// given.
    /// </summary>
    public TimeSpan? Delay
    {
        get;
        init => field = value is null || value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Delay), "delay can't be less than zero.");
    }

    /// <summary>
    /// Why it was rejected, for a queue that records it: the error's own text for an error unless given.
    /// <c>reason="warehouse {msg.warehouse} is closed"</c>.
    /// </summary>
    public Computed<string>? Reason { get; init; }
}

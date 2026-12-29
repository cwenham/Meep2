using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Holds each message until the Send above it has finished with it, and the broker or server has confirmed it where
/// the Send can tell, then passes it on; or emits an error in its place if the send failed or wasn't confirmed in time.
/// In Meeplang: <c>Confirm</c>, indented under the <c>Send</c> it confirms, or <c>Confirm within=5s</c>
/// (acknowledgements.md, Q685).
/// </summary>
/// <remarks>
/// <para>
/// Every Send is a passthrough: messages go on downstream before they're sent (Q157). Confirm is how a pipeline waits
/// for the sending, as a publisher waits for a broker's confirms. It waits for every passthrough module above it that
/// the message, or what it was made from, went through: a Send that knows only once the broker answers, as
/// <c>Send.RabbitMQ</c> does, settles its receipt then; any other is confirmed once it has handled the message without
/// an error. Modules in other branches that the same message reached aren't waited for.
/// </para>
/// <para>
/// A message waits here, leases and all, until then, so an <c>Ack</c> below acknowledges the message it came from only
/// once what was made from it has been sent: consume, transform, publish, then acknowledge, without losing anything if
/// the pipeline stops in between. Messages are passed on as they're confirmed, not necessarily in the order they came.
/// An error is passed on at once, unless it came from a Send this waits for: that's told in the error Confirm makes of
/// the message the Send failed on, rather than twice. A message that passed through nothing that sends, such as one no Send above it takes,
/// is passed on at once too.
/// </para>
/// </remarks>
[Verb("Confirm")]
[EmitsInput]
[WaitsForSends]
[Sensitivity(Sensitivity.Benign)]
public sealed class Confirm(ConfirmParameters parameters) : AInflection<Message>
{
    /// <summary>How long a message waits for its sends to be confirmed when <c>within=</c> isn't given.</summary>
    public static readonly TimeSpan DefaultWithin = TimeSpan.FromSeconds(30);

    // The messages waiting, in the order they came, with their receipts and when they're due. Guarded by locking it, as
    // receipts are settled on other threads.
    private readonly List<Waiting> _waiting = [];
    private int _settled;

    private sealed record Waiting(Message Message, IReadOnlyList<SendReceipt> Receipts, DateTimeOffset Due)
    {
        // Ready once every receipt is settled, or one has failed, since the message can't be confirmed then.
        public bool Ready => Receipts.All(r => r.IsSettled) || Receipts.Any(r => r.Failure is not null);
    }

    private TimeSpan Within => parameters.Within ?? DefaultWithin;

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage error)
        {
            // An error from a Send this waits for is told in the error made of the message it failed to send, so it
            // isn't passed on as well; any other error is.
            if (!context.ReceiptsFor(error).Any(r => r.Module.Number == error.EmittedBy?.Number))
                context.Emit(error);
            return ValueTask.CompletedTask;
        }
        var receipts = context.ReceiptsFor(message);
        var waiting = new Waiting(message, receipts, context.Time.GetUtcNow() + Within);
        if (waiting.Ready)
        {
            Settle(context, waiting);
            return ValueTask.CompletedTask;
        }

        context.Keep(message);
        lock (_waiting)
        {
            _waiting.Add(waiting);
            WakeUp(context);
        }
        foreach (var receipt in receipts)
            _ = receipt.Settled.ContinueWith(_ => Settled(context), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return ValueTask.CompletedTask;
    }

    // A receipt was settled: a message may be ready.
    private void Settled(ModuleContext context)
    {
        lock (_waiting)
        {
            _settled++;
            WakeUp(context);
        }
    }

    // Asks for a flush when the next message is due: now if a receipt was settled, or when the soonest runs out of
    // time. A request replaces the last, so it's made under the lock.
    private void WakeUp(ModuleContext context)
    {
        if (_settled > 0)
        {
            context.FlushAfter(TimeSpan.Zero);
            return;
        }
        if (_waiting.Count == 0)
            return;
        var wait = _waiting.Min(w => w.Due) - context.Time.GetUtcNow();
        context.FlushAfter(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override async ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        // When the pipeline has nothing else left to do, sends may still be waiting for their confirms, which come from
        // outside: wait for them, each as long as within= allows, unless the pipeline is stopping.
        if (context.Finishing && !context.Stopping.IsCancellationRequested)
        {
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Stopping);
            await WaitForReceiptsAsync(context, stopping.Token).ConfigureAwait(false);
        }

        List<Waiting> due = [];
        lock (_waiting)
        {
            _settled = 0;
            var now = context.Time.GetUtcNow();
            foreach (var waiting in _waiting.ToList())
            {
                if (waiting.Ready || waiting.Due <= now || context.Finishing)
                {
                    due.Add(waiting);
                    _waiting.Remove(waiting);
                }
            }
            WakeUp(context);
        }
        foreach (var waiting in due)
            Settle(context, waiting);
    }

    private async Task WaitForReceiptsAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        List<Waiting> waiting;
        lock (_waiting)
            waiting = [.. _waiting];
        foreach (var each in waiting)
        {
            var left = each.Due - context.Time.GetUtcNow();
            if (each.Ready || left <= TimeSpan.Zero)
                continue;
            var settled = Task.WhenAll(each.Receipts.Select(r => r.Settled));
            try
            {
                await Task.WhenAny(settled, LongTimer.DelayAsync(left, context.Time, cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (cancellationToken.IsCancellationRequested)
                return;
        }
    }

    // Passes the message on if every send was confirmed, or emits an error made from it in its place.
    private void Settle(ModuleContext context, Waiting waiting)
    {
        var message = waiting.Message;
        if (Why(waiting, context.Stopping.IsCancellationRequested) is not { } why)
        {
            context.Emit(message);
            return;
        }
        context.Emit(new ErrorMessage { Error = why, Parents = new Parents(message) });
    }

    private string? Why(Waiting waiting, bool stopping)
    {
        var failed = waiting.Receipts.Where(r => r.Failure is not null).ToList();
        if (failed.Count > 0)
            return string.Join(" ", failed.Select(r => $"{r.Module} couldn't send it: {r.Failure}."));
        var unsettled = waiting.Receipts.Where(r => !r.IsSettled).Select(r => r.Module.ToString()).ToList();
        if (unsettled.Count == 0)
            return null;
        var names = string.Join(" and ", unsettled);
        return stopping
            ? $"The pipeline stopped before {names} confirmed it was sent."
            : $"{names} didn't confirm it was sent within {DurationText.Write(Within)}.";
    }
}

/// <summary>Parameters for <see cref="Confirm"/>.</summary>
public sealed record ConfirmParameters
{
    /// <summary>
    /// How long a message waits for its sends to be confirmed before it becomes an error, 30 seconds unless given.
    /// </summary>
    public TimeSpan? Within
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Within), "within must be longer than zero.");
    }
}

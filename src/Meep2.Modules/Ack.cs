using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Tells the queue or broker a message came from that it has been dealt with, so it isn't delivered again: a consumer
/// acknowledgement. In Meeplang: <c>Ack</c>, where the pipeline has finished with the message, or <c>Ack requeue=true</c>
/// to have a failed one delivered again (acknowledgements.md, Q684).
/// </summary>
/// <remarks>
/// <para>
/// It works for any source whose messages carry a lease that implements <see cref="IAckLease"/>, as a plugin's
/// <c>Listen.RabbitMQ</c> does, on the message or on anything made from it. It acknowledges a message, and rejects an
/// error or a batch holding one, unless <c>reject=</c> says otherwise; a rejected message is given up on (sent to a
/// dead-letter queue, if the queue has one) unless <c>requeue=</c> says to deliver it again. It then passes the message
/// on, so what comes after it knows it's been acknowledged. To reject a message that isn't an error, put
/// <see cref="Reject"/> in the branch that decides to.
/// </para>
/// <para>
/// A message is settled once, by whichever Ack reaches it first, so where a message is split into pieces, gather them
/// back with <c>Batch by fam.X</c> before acknowledging, or the first piece acknowledges it for all. A message with no
/// such lease is an error, since nothing would be acknowledged; an error with none is passed on as it is. An error Ack
/// rejects is still logged, but it doesn't count towards stopping the pipeline, so bad messages can't stop a consumer.
/// </para>
/// </remarks>
[Verb("Ack")]
[EmitsInput]
public sealed class Ack(AckParameters parameters) : AInflection<Message>, IHasExit<AckParameters>
{
    /// <summary>
    /// The queue, for an error, which it's told of as the reason; if the error is too sensitive for that, it's told only
    /// what can be said anywhere, so nothing is refused.
    /// </summary>
    public static Exit ExitWith(AckParameters parameters, bool forErrors) =>
        forErrors ? Exit.Somewhere(encrypted: true) with { MayBeNone = true } : Exit.None;

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var leases = Verdict.LeasesOf(message, context, "Ack");
        if (leases.Count == 0)
            return;

        Verdict verdict;
        try
        {
            var reject = parameters.Reject?.Evaluate(message) ?? Failed(message);
            verdict = reject
                ? new Verdict(true, parameters.Requeue?.Evaluate(message) ?? false, Verdict.ErrorIn(message, leases, context))
                : Verdict.Acknowledge;
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        await verdict.ApplyAsync(message, leases, context, cancellationToken).ConfigureAwait(false);
    }

    // An error, or a batch that gathered one, as Batch by fam.X does when a piece failed.
    private static bool Failed(Message message) =>
        message is ErrorMessage || message is Batched batch && batch.Items.Any(item => item is ErrorMessage);
}

/// <summary>Parameters for <see cref="Ack"/>.</summary>
public sealed record AckParameters
{
    /// <summary>
    /// Whether to reject the message rather than acknowledge it: by default, whether it's an error, or a batch holding
    /// one. <c>reject="{msg.Status >= 500}"</c> decides for each message.
    /// </summary>
    public Computed<bool>? Reject { get; init; }

    /// <summary>
    /// Whether a rejected message is delivered again rather than given up on. False unless given: a message that
    /// failed once will usually fail again, and a queue's dead-letter queue is where to look at it.
    /// </summary>
    public Computed<bool>? Requeue { get; init; }
}

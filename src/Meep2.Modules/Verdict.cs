using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// How <see cref="Ack"/> or <see cref="Reject"/> settles a message with the queue it came from: acknowledged, or
/// rejected, delivered again or not, and why.
/// </summary>
internal sealed record Verdict(bool Rejects, bool Requeue = false, string? Reason = null)
{
    /// <summary>Acknowledges the message: the queue can forget it.</summary>
    public static readonly Verdict Acknowledge = new(false);

    /// <summary>
    /// The leases on <paramref name="message"/> that want it settled. When there are none, an error is passed on as it
    /// is and anything else gets an error saying <paramref name="verb"/> had nothing to settle, and the result is empty.
    /// </summary>
    public static IReadOnlyList<IAckLease> LeasesOf(Message message, ModuleContext context, string verb)
    {
        var leases = message.Leases.OfType<IAckLease>().ToList();
        if (leases.Count > 0)
            return leases;
        if (message is ErrorMessage)
            context.Emit(message);
        else
            context.EmitError($"{verb} settles messages taken from a queue, but this one didn't come from anything that wants acknowledging, so there's nothing to settle.");
        return [];
    }

    /// <summary>
    /// Settles each lease with this verdict, and passes the message on. A rejected error is answered, so it doesn't
    /// count towards stopping the pipeline. If a lease can't be settled, an error says so in the message's place.
    /// </summary>
    public async ValueTask ApplyAsync(Message message, IReadOnlyList<IAckLease> leases, ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var lease in leases)
        {
            try
            {
                if (Rejects)
                    await lease.RejectAsync(message, Requeue, Reason, cancellationToken).ConfigureAwait(false);
                else
                    await lease.AckAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.EmitError($"Couldn't {(Rejects ? "reject" : "acknowledge")} the message: {exception.Message}", exception);
                return;
            }
        }
        if (Rejects && message is ErrorMessage error)
            context.Answered(error);
        context.Emit(message);
    }

    /// <summary>
    /// The error that made a message fail, for the queue's records: its own, or the first in a batch. If the message is too
    /// sensitive to go where the queue is, it's only what the error can say anywhere, or nothing (sensitivity.md, Q848).
    /// </summary>
    public static string? ErrorIn(Message message, IReadOnlyList<IAckLease> leases, ModuleContext context)
    {
        var error = message switch
        {
            ErrorMessage itself => itself,
            Batched batch => batch.Items.OfType<ErrorMessage>().FirstOrDefault(),
            _ => null,
        };
        if (error is null || leases.All(lease => context.IsClear(message.Sensitivity, lease.Exit)))
            return error?.Error;
        return error.SafeText.Length > 0 ? error.SafeText : null;
    }
}

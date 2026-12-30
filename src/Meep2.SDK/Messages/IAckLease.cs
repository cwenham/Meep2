using Meep2.SDK.Security;

namespace Meep2.SDK.Messages;

/// <summary>
/// A lease for a message taken from something that wants to be told when the message has been dealt with, such as a
/// queue that redelivers what isn't acknowledged: a RabbitMQ delivery, a Kafka offset, an SQS receipt. The core
/// <c>Ack</c> verb settles it, where the pipeline says (Q684).
/// </summary>
/// <remarks>
/// <para>
/// A plugin's Listen emits each message it takes with a lease that implements this, and the pipeline acknowledges it
/// with the ordinary <c>Ack</c>, which finds the lease on the message or on anything made from it. The plugin needs no
/// Ack of its own, as a plugin that serves requests needs no reply verb (<see cref="IReplyLease"/>).
/// </para>
/// <para>
/// A message is settled once: the first <see cref="AckAsync"/> or <see cref="RejectAsync"/> wins, and later ones return
/// false without doing anything, so a message split into pieces can be acknowledged by whichever piece gets there first.
/// Gather the pieces back first (<c>Batch by fam.X</c>) to acknowledge it only once they're all done. What a lease does
/// with a message no one settled, when its last piece leaves the pipeline, is the plugin's to decide and document.
/// </para>
/// <para>
/// Throw if the acknowledgement can't be sent, as when the connection it came on has gone; <c>Ack</c> reports that as
/// an error rather than letting it escape.
/// </para>
/// </remarks>
public interface IAckLease
{
    /// <summary>
    /// Where a rejection's reason goes, which decides how sensitive one may be (sensitivity.md, Q848). Unless the lease
    /// says, it's another machine, over a connection that may not be encrypted, so a reason worked out from a message that's
    /// compromising or above can't be given.
    /// </summary>
    Exit Exit => Exit.Somewhere(encrypted: false);

    /// <summary>Whether the message has been acknowledged or rejected already.</summary>
    bool IsSettled { get; }

    /// <summary>Says the message has been dealt with, so it won't come again.</summary>
    /// <param name="message">The message being acknowledged: the one that carried the lease, or one made from it.</param>
    /// <param name="cancellationToken">Cancels the acknowledgement, as when the pipeline is stopping.</param>
    /// <returns>True if this settled it; false if it had been settled already.</returns>
    ValueTask<bool> AckAsync(Message message, CancellationToken cancellationToken);

    /// <summary>Says the message couldn't be dealt with.</summary>
    /// <param name="message">The message being rejected, often an error made from the one that carried the lease.</param>
    /// <param name="requeue">
    /// Whether it should be delivered again, to this pipeline or another consumer, rather than given up on (which, for
    /// a queue with one, sends it to its dead-letter queue).
    /// </param>
    /// <param name="reason">Why, for a protocol that can carry it, or null.</param>
    /// <param name="cancellationToken">Cancels the rejection, as when the pipeline is stopping.</param>
    /// <returns>True if this settled it; false if it had been settled already.</returns>
    ValueTask<bool> RejectAsync(Message message, bool requeue, string? reason, CancellationToken cancellationToken);
}

using Meep2.SDK.Security;

namespace Meep2.SDK.Messages;

/// <summary>
/// A lease a <c>Send</c> without an address can reply through, for a request that came from something other than
/// Meep's own Listens: a plugin's MCP server, gRPC service, chat webhook or queue consumer.
/// </summary>
/// <remarks>
/// <para>
/// A module that serves a protocol Meep doesn't know emits each request with a lease that implements this, as
/// <see cref="Modules.ModuleContext.Emit(Message, Lease)"/> takes any lease. A pipeline answers it with the ordinary
/// <c>Send</c>: one with no address, which writes through this lease instead of an HTTP request or a connection.
/// </para>
/// <para>
/// The lease owns the protocol's envelope and the mapping from a status to its own error shape. It should throw if
/// the request has already been answered, or if the connection has gone; <c>Send</c> reports that as an error, as it
/// does for an HTTP request answered twice, rather than letting it escape.
/// </para>
/// </remarks>
public interface IReplyLease
{
    /// <summary>
    /// Where a reply goes, which decides how sensitive one may be (sensitivity.md, Q848). Unless the lease says, it's
    /// another machine, over a connection that may not be encrypted, so nothing compromising or above can be sent by it. A
    /// lease for a request over the network gives <see cref="Security.Exit.ToClient"/>, which knows a client on this machine
    /// from one behind a proxy; one that replies some other way, as to a queue, gives
    /// <see cref="Security.Exit.To(string, bool, bool)"/> with where its replies go.
    /// </summary>
    Exit Exit => Exit.Somewhere(encrypted: false);

    /// <summary>
    /// Writes a reply.
    /// </summary>
    /// <param name="message">The message being sent: the one that carried the lease, or one made from it.</param>
    /// <param name="text">
    /// What <c>Send</c>'s <c>text=</c> evaluated to, or null when <c>Send</c> was given no text and should reply with
    /// the message itself. A lease that has no use for the message's body may treat null as empty text.
    /// </param>
    /// <param name="status">
    /// The status to answer with: 200 unless <c>Send</c>'s <c>status=</c> says otherwise, and 500 for an error unless
    /// <c>error-status=</c> does. A protocol without statuses can use it only to tell success from failure.
    /// </param>
    /// <param name="contentType">
    /// What <c>Send</c>'s <c>content-type=</c> evaluated to, or null when it wasn't given and the lease should use the
    /// message's own media type, if it has one.
    /// </param>
    /// <param name="cancellationToken">Cancels the write, as when the pipeline is stopping.</param>
    Task ReplyAsync(Message message, string? text, int status, string? contentType, CancellationToken cancellationToken);
}

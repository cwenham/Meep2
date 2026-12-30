using Meep2.SDK.Security;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// What Send's TCP and WebSocket inflections share: errors left alone, the address and text worked out for each
/// message, a connection shared by address, and sending through it with retries and a timeout. Each inflection says
/// how it checks its address and makes its connection.
/// </summary>
/// <typeparam name="TParameters">The inflection's parameters.</typeparam>
public abstract class ConnectionSend<TParameters> : APassthrough<Message>, IAsyncDisposable, ISendsTo, IDryTarget
    where TParameters : SendConnectionParameters
{
    private protected ConnectionSend(TParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        Parameters = parameters;
    }

    /// <inheritdoc/>
    public Computed<string> Address => Parameters.Url;

    private protected TParameters Parameters { get; }

    /// <summary>
    /// What a connection that answers challenges adds to its key, so it isn't shared with Sends that don't, or that
    /// answer with another credential, once the message is found to hold <c>meep.files.read</c> for the credential and
    /// its key. Empty for a Send without <c>credential=</c>.
    /// </summary>
    private protected static string Proves(SendConnectionParameters parameters, Message message, ModuleContext context)
    {
        if (parameters.Credential is not { } credential || parameters.Identity is not { } identity)
            return "";
        context.DemandFile(MeepPermissions.FilesRead, message, Meep2.Shared.HomeFolder.Expand(credential), writtenInFull: true, carryMark: false);
        context.DemandFile(MeepPermissions.FilesRead, message, Meep2.Shared.HomeFolder.Expand(identity), writtenInFull: true, carryMark: false);
        return $" proving with {credential}";
    }

    /// <summary>The connections this module has joined, by address.</summary>
    private protected Connections Joined { get; } = new();

    /// <inheritdoc/>
    protected sealed override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage error)
        {
            context.LeftAlone(error);
            return;
        }
        MessageAddress address;
        string? text;
        try
        {
            address = AddressFor(message);
            text = Parameters.Text?.Evaluate(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        if (WhyNot(address) is { } why)
        {
            context.EmitError(why);
            return;
        }
        var reach = DemandReach(address, message, context);
        var client = Join(address, reach, message, context);
        await Connections.SendAsync(client, message, text, End, Parameters, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The address it would have sent to, checked as it would be, with its credential's files (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context)
    {
        var address = AddressFor(message);
        if (WhyNot(address) is { } why)
            return new DryAction(address.Text) { Refused = why };
        return DryAction.Demanding(address.Text, () =>
        {
            DemandReach(address, message, context);
            Proves(Parameters, message, context);
        });
    }

    // What's sent is the message itself, unless text= says something the pipeline wrote in full.
    private MessageAddress AddressFor(Message message) => MessageAddress.For(Parameters.Url, message).Sending(message, SendsMessage(Parameters));

    private static bool SendsMessage(TParameters parameters) => parameters.Text is null or { ReadsMessage: true };

    /// <summary>The server at the address <paramref name="parameters"/> give, if the address or what's sent is worked out from the message.</summary>
    private protected static Exit ExitOf(TParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return !forErrors && (SendsMessage(parameters) || parameters.Url.ReadsMessage) ? Exit.To(parameters.Url) : Exit.None;
    }

    /// <summary>Why this inflection doesn't take the address, as an error says it, or null if it does.</summary>
    private protected abstract string? WhyNot(MessageAddress address);

    /// <summary>
    /// Checks that <paramref name="message"/> may send to an address this inflection takes (<c>meep.network.send</c>),
    /// throwing <see cref="SDK.Security.PermissionDeniedException"/> if not, and that what's sent isn't too sensitive to go
    /// there, throwing <see cref="SDK.Security.NotClearedException"/> if it is, and says which addresses it may reach.
    /// </summary>
    private protected abstract NetworkReach DemandReach(MessageAddress address, Message message, ModuleContext context);

    /// <summary>The connection to send through to an address checked already, joined if this module hasn't used it before.</summary>
    private protected abstract SharedClient Join(MessageAddress address, NetworkReach reach, Message message, ModuleContext context);

    /// <summary>What ends each message written, or null for the connection's own way.</summary>
    private protected virtual string? End => null;

    /// <summary>Leaves the connections it used, which close once nothing uses them.</summary>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Joined.DisposeAsync();
    }
}

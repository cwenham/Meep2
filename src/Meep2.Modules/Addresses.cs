using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// An address worked out for one message, and whether the pipeline wrote its host and port in full, so the message
/// didn't choose where it goes (<see cref="ComputedText.HostWrittenInFull"/>, lineage-holds.md, Q372).
/// </summary>
/// <param name="Text">The address.</param>
/// <param name="HostWrittenInFull">Whether the pipeline wrote its host and port in full.</param>
internal sealed record MessageAddress(string Text, bool HostWrittenInFull)
{
    /// <summary>
    /// How sensitive what's let out by going there is: the message's level, if the address was worked out from it, or
    /// anything else that's sent was, and otherwise benign, since the other end learns nothing of it (sensitivity.md, Q849).
    /// </summary>
    public Sensitivity LetsOut { get; init; } = Sensitivity.Benign;

    /// <summary>Works out <paramref name="address"/> for <paramref name="message"/>.</summary>
    /// <exception cref="EvaluationException">It couldn't be worked out for this message.</exception>
    public static MessageAddress For(Computed<string> address, Message message)
    {
        var pieces = address.Pieces(message);
        return new(pieces.Joined(), pieces.HostWrittenInFull()) { LetsOut = address.ReadsMessage ? message.Sensitivity : Sensitivity.Benign };
    }

    /// <summary>The address, for something worked out from <paramref name="message"/> to be sent to it, or the message itself, if <paramref name="sendsIt"/>.</summary>
    public MessageAddress Sending(Message message, bool sendsIt) => sendsIt ? this with { LetsOut = message.Sensitivity } : this;

    /// <summary>
    /// What a dry run says of a module that would have sent to, or fetched from, this address on the web (Q445, Q446): the
    /// address, and whether it would have been refused, and why.
    /// </summary>
    /// <param name="label">The verb and inflection, for its refusal of an address that isn't on the web, as in "Send.HTTP".</param>
    /// <param name="message">The message.</param>
    /// <param name="context">The module's context.</param>
    public DryAction DryWeb(string label, Message message, ModuleContext context) =>
        Addresses.IsWeb(Text, out var uri)
            ? DryAction.Demanding(Text, () => CheckedAddress.Check(uri!, this, message, context))
            : new DryAction(Text) { Refused = $"{label} needs an http or https address, not {Text}" };
}

/// <summary>
/// A web address a message may send to, as checking it (<c>meep.network.send</c>, and how sensitive what's sent is) said:
/// which addresses it may be at, and whether the pipeline wrote its host and port in full. Following a redirect checks
/// where it leads.
/// </summary>
/// <param name="Address">The address.</param>
/// <param name="Reach">The addresses it may be at.</param>
/// <param name="Written">The address as it was worked out: who wrote its host, and how sensitive what's sent there is.</param>
internal sealed record CheckedAddress(Uri Address, NetworkReach Reach, MessageAddress Written)
{
    /// <summary>Checks that <paramref name="message"/> may send to <paramref name="address"/>, and that what's sent isn't too sensitive to go there.</summary>
    /// <param name="address">The address.</param>
    /// <param name="written">The address as it was worked out for the message.</param>
    /// <param name="message">The message it's sent for.</param>
    /// <param name="context">The module sending it.</param>
    /// <exception cref="PermissionDeniedException">The message doesn't hold <c>meep.network.send</c> for it.</exception>
    /// <exception cref="NotClearedException">What's sent is too sensitive to go there.</exception>
    public static CheckedAddress Check(Uri address, MessageAddress written, Message message, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(context);
        var reach = context.DemandEndpoint(MeepPermissions.NetworkSend, message, address.IdnHost, address.Port, writtenInFull: written.HostWrittenInFull);
        context.DemandClear(written.LetsOut, Exit.To(address, written.HostWrittenInFull));
        return new(address, reach, written);
    }

    /// <summary>
    /// Where a redirect to <paramref name="next"/> leads, checked. The same host and port needs nothing more. An upgrade
    /// from http to https on the same host, from http's own port to https's, is the same target (Q374), so it's checked
    /// as this was, for its new port. Anywhere else was chosen by what came back, not by the pipeline, so it's checked as
    /// a message's own choice would be (lineage-holds.md, Q372).
    /// </summary>
    /// <exception cref="PermissionDeniedException">The message doesn't hold <c>meep.network.send</c> for where it leads.</exception>
    /// <exception cref="NotClearedException">What's sent is too sensitive to go where it leads.</exception>
    public CheckedAddress Redirected(Uri next, Message message, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (SameHost(Address, next) && next.Port == Address.Port)
            return this with { Address = next };
        return Check(next, Written with { HostWrittenInFull = Written.HostWrittenInFull && Upgrades(Address, next) }, message, context);
    }

    /// <summary>
    /// Whether a redirect from <paramref name="from"/> to <paramref name="to"/> upgrades it to https on the same host, from
    /// http's own port to https's, so it's the same target (Q374).
    /// </summary>
    internal static bool Upgrades(Uri from, Uri to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        return SameHost(from, to) && from.Scheme == Uri.UriSchemeHttp && to.Scheme == Uri.UriSchemeHttps && from.IsDefaultPort && to.IsDefaultPort;
    }

    private static bool SameHost(Uri one, Uri other) => string.Equals(one.IdnHost, other.IdnHost, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Tells web addresses and file paths apart, for Fetch's inflections.</summary>
internal static class Addresses
{
    /// <summary>Whether an address is an http or https address.</summary>
    public static bool IsWeb(string address, out Uri? uri) =>
        Uri.TryCreate(address, UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// The file path an address names: a file:// address, or a path such as <c>~/data.json</c>, <c>/var/data.json</c>
    /// or <c>data.json</c>. Null for an address with another scheme, such as https.
    /// </summary>
    public static string? FilePath(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return uri.IsFile ? uri.LocalPath : null;
        return address.Length > 0 ? address : null;
    }
}

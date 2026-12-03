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
    /// <summary>Works out <paramref name="address"/> for <paramref name="message"/>.</summary>
    /// <exception cref="EvaluationException">It couldn't be worked out for this message.</exception>
    public static MessageAddress For(Computed<string> address, Message message)
    {
        var pieces = address.Pieces(message);
        return new(pieces.Joined(), pieces.HostWrittenInFull());
    }
}

/// <summary>
/// A web address a message may send to, as checking it (<c>meep.network.send</c>) said: which addresses it may be at, and
/// whether the pipeline wrote its host and port in full. Following a redirect checks where it leads.
/// </summary>
/// <param name="Address">The address.</param>
/// <param name="Reach">The addresses it may be at.</param>
/// <param name="WrittenInFull">Whether the pipeline wrote its host and port in full, so no message chose them.</param>
internal sealed record CheckedAddress(Uri Address, NetworkReach Reach, bool WrittenInFull)
{
    /// <summary>Checks that <paramref name="message"/> may send to <paramref name="address"/>.</summary>
    /// <param name="address">The address.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote its host and port in full (<see cref="MessageAddress.HostWrittenInFull"/>).</param>
    /// <param name="message">The message it's sent for.</param>
    /// <param name="context">The module sending it.</param>
    /// <exception cref="PermissionDeniedException">The message doesn't hold <c>meep.network.send</c> for it.</exception>
    public static CheckedAddress Check(Uri address, bool writtenInFull, Message message, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(context);
        var reach = context.DemandEndpoint(MeepPermissions.NetworkSend, message, address.IdnHost, address.Port, writtenInFull: writtenInFull);
        return new(address, reach, writtenInFull);
    }

    /// <summary>
    /// Where a redirect to <paramref name="next"/> leads, checked. The same host and port needs nothing more. An upgrade
    /// from http to https on the same host, from http's own port to https's, is the same target (Q374), so it's checked
    /// as this was, for its new port. Anywhere else was chosen by what came back, not by the pipeline, so it's checked as
    /// a message's own choice would be (lineage-holds.md, Q372).
    /// </summary>
    /// <exception cref="PermissionDeniedException">The message doesn't hold <c>meep.network.send</c> for where it leads.</exception>
    public CheckedAddress Redirected(Uri next, Message message, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (SameHost(Address, next) && next.Port == Address.Port)
            return this with { Address = next };
        return Check(next, WrittenInFull && Upgrades(Address, next), message, context);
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

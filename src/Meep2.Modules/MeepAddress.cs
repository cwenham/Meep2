using System.Diagnostics.CodeAnalysis;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// A meep:// address: a daemon and one of its inboxes, as in <c>meep://blackberry.local/Frames</c> or
/// <c>meep://10.0.0.5:7390/Frames</c> (meep-transport.md, Q449). A Listen's may leave out the host, as in
/// <c>meep:///Frames</c> or <c>meep://:7390/Frames</c>.
/// </summary>
/// <param name="Host">The daemon's host, or null for a Listen's own.</param>
/// <param name="Port">The port, or null for the daemon's own <c>listen</c> port.</param>
/// <param name="Inbox">The inbox's name.</param>
public sealed record MeepAddress(string? Host, int? Port, string Inbox)
{
    /// <summary>The scheme.</summary>
    public const string Scheme = "meep";

    /// <summary>The port a daemon's <c>listen</c> takes unless its settings say otherwise, which meep:// assumes.</summary>
    public const int DefaultPort = Peers.MeepPort;

    /// <summary>The path a daemon takes inboxes under, before the inbox's name.</summary>
    public const string PathPrefix = "/meep/";

    /// <summary>The port it reaches.</summary>
    public int PortOrDefault => Port ?? DefaultPort;

    /// <summary>The address as a sender writes it and signs it: <c>meep://host:port/Inbox</c>, port included.</summary>
    public string Signed => $"{Scheme}://{HostForUri}:{PortOrDefault}/{Inbox}";

    /// <summary>The WebSocket it's carried on, always over TLS (Q451).</summary>
    public Uri WebSocket => new($"wss://{HostForUri}:{PortOrDefault}{PathPrefix}{Uri.EscapeDataString(Inbox)}");

    private string HostForUri => Host is { } host && host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]" : Host ?? "localhost";

    /// <summary>Reads a meep:// address, saying why not if it isn't one.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out MeepAddress? address, out string? why)
    {
        address = null;
        why = null;
        const string start = Scheme + "://";
        if (text is null || !text.StartsWith(start, StringComparison.OrdinalIgnoreCase))
        {
            why = $"needs a meep:// address, not {text}";
            return false;
        }
        var rest = text[start.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            why = $"names no inbox, as in meep://host/Inbox: {text}";
            return false;
        }
        var authority = rest[..slash];
        var inbox = rest[(slash + 1)..].TrimEnd('/');
        if (WhyNotInbox(inbox) is { } badInbox)
        {
            why = badInbox;
            return false;
        }
        string? host = null;
        int? port = null;
        if (authority.Length > 0)
        {
            if (!Uri.TryCreate($"tcp://{(authority.StartsWith(':') ? "localhost" + authority : authority)}", UriKind.Absolute, out var parsed))
            {
                why = $"has a host and port that can't be read: {authority}";
                return false;
            }
            host = authority.StartsWith(':') ? null : parsed.Host.Trim('[', ']');
            port = parsed.IsDefaultPort || parsed.Port <= 0 ? null : parsed.Port;
        }
        address = new MeepAddress(host, port, inbox);
        return true;
    }

    /// <summary>
    /// Why <paramref name="inbox"/> can't be an inbox's name, or null if it can: one or more letters, digits, <c>-</c>,
    /// <c>_</c> or <c>.</c>. Names starting <c>@</c> are kept for the daemon's own (Q465).
    /// </summary>
    public static string? WhyNotInbox(string inbox)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        if (inbox.StartsWith('@'))
            return $"names the inbox {inbox}, but names starting with @ are kept for the daemon's own inboxes";
        if (inbox.Length is 0 or > 128 || !inbox.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return $"names the inbox \"{inbox}\", but an inbox's name is 1 to 128 letters, digits, -, _ or .";
        return null;
    }

    /// <inheritdoc/>
    public override string ToString() => Host is null && Port is null ? $"{Scheme}:///{Inbox}" : Signed;
}

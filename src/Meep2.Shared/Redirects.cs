using System.Net;

namespace Meep2.Shared;

/// <summary>Says where a server's redirect leads, for an error about one that isn't followed.</summary>
public static class Redirects
{
    /// <summary>
    /// Where an answer redirects to, in words fit for an error or a log, or null if it isn't a redirect: the scheme, host
    /// and port, as in <c>wss://example.com:8443</c>, or <c>another path there</c> for the server that was asked. Never a
    /// path, a query or a user name, which are the server's to choose and may hold a token.
    /// </summary>
    /// <param name="status">The status the server answered with.</param>
    /// <param name="asked">The address that was asked for.</param>
    /// <param name="location">The answer's <c>Location</c> header, if it had one.</param>
    public static string? WhereTo(HttpStatusCode status, Uri asked, string? location)
    {
        ArgumentNullException.ThrowIfNull(asked);
        if ((int)status is < 300 or >= 400 || string.IsNullOrEmpty(location))
            return null;
        if (!Uri.TryCreate(asked, location, out var to)
            || to.Scheme is not ("http" or "https" or "ws" or "wss")
            || to.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || to.Host.Length > 255)
            return "an address that can't be read";
        if (to.Host == asked.Host && to.Port == asked.Port && IsEncrypted(to) == IsEncrypted(asked))
            return "another path there";
        return to.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    private static bool IsEncrypted(Uri address) => address.Scheme is "https" or "wss";
}

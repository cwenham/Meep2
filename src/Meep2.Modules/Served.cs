using System.Net;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Microsoft.AspNetCore.Http;

namespace Meep2.Modules;

/// <summary>Where what's sent back to a client of a Listen goes, for checking how sensitive it may be (sensitivity.md, Q848).</summary>
internal static class Served
{
    /// <summary>
    /// Where a reply to a request, or down a WebSocket it opened, goes: this machine, for a client at a loopback address,
    /// and otherwise another. A request a proxy on this machine passes on, which says so in its headers, came from
    /// elsewhere, over a connection that's as private as the proxy says.
    /// </summary>
    public static Exit To(HttpContext http)
    {
        var headers = http.Request.Headers;
        if (http.Connection.RemoteIpAddress is not { } address)
            return Exit.Somewhere(http.Request.IsHttps);
        var client = Peers.ClientOf(address);
        var forwarded = headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Forwarded-For");
        return forwarded && IPAddress.IsLoopback(address)
            ? Exit.Somewhere(encrypted: SaysHttps(headers)) with { Place = $"whoever is behind the proxy at {client}", ChosenByMessage = true }
            : Exit.To(client, http.Request.IsHttps);
    }

    // Whether a proxy says the client reached it by https: every hop, if it lists several.
    private static bool SaysHttps(IHeaderDictionary headers)
    {
        if (headers.TryGetValue("Forwarded", out var forwarded))
        {
            var hops = forwarded.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return hops.Length > 0 && hops.All(hop => hop.Split(';', StringSplitOptions.TrimEntries).Any(part =>
                part.Equals("proto=https", StringComparison.OrdinalIgnoreCase) || part.Equals("proto=\"https\"", StringComparison.OrdinalIgnoreCase)));
        }
        var protocols = headers["X-Forwarded-Proto"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return protocols.Length > 0 && protocols.All(protocol => protocol.Equals("https", StringComparison.OrdinalIgnoreCase) || protocol.Equals("wss", StringComparison.OrdinalIgnoreCase));
    }
}

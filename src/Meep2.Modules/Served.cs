using System.Net;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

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

    // Whether a proxy says the client reached it by https, at every hop if it lists several. Each of the two headers that's
    // there has to say so: a proxy may write one, and pass on the other as the client sent it (Q1008).
    private static bool SaysHttps(IHeaderDictionary headers)
    {
        var forwarded = headers.ContainsKey("Forwarded");
        var protocol = headers.ContainsKey("X-Forwarded-Proto");
        return (forwarded || protocol)
            && (!forwarded || Every(headers["Forwarded"], hop => hop.Split(';', StringSplitOptions.TrimEntries).Any(part => Is(part, "proto=https") || Is(part, "proto=\"https\""))))
            && (!protocol || Every(headers["X-Forwarded-Proto"], hop => Is(hop, "https") || Is(hop, "wss")));
    }

    // Whether there are any hops in a header's list, and all of them pass.
    private static bool Every(StringValues header, Predicate<string> passes)
    {
        var hops = header.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return hops.Length > 0 && Array.TrueForAll(hops, passes);
    }

    private static bool Is(string text, string expected) => text.Equals(expected, StringComparison.OrdinalIgnoreCase);
}

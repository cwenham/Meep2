namespace Meep2.SDK.Security;

/// <summary>What a reverse proxy says, in a request's headers, of the client it passed the request on for (sensitivity.md, Q967, Q1002, Q1008).</summary>
internal static class ProxyHeaders
{
    private const string Forwarded = "Forwarded";
    private const string ForwardedProtocol = "X-Forwarded-Proto";

    // Only a proxy has a reason to send any of these, and some send only one.
    private static readonly string[] s_all = [Forwarded, "X-Forwarded-For", ForwardedProtocol, "X-Forwarded-Host", "X-Real-IP", "Via"];

    /// <summary>Whether a request's headers say a proxy passed it on.</summary>
    public static bool ArePresent(Func<string, string?> header) => Array.Exists(s_all, name => header(name) is not null);

    /// <summary>
    /// Whether they say the client reached the proxy by https: at every hop, if they list several. If they don't say, as
    /// when there's only <c>Via</c>, it's taken not to have. Each of the two headers that can say so must, if it's there: a
    /// proxy may write one, and pass on the other as the client sent it (Q1008).
    /// </summary>
    public static bool SayEncrypted(Func<string, string?> header)
    {
        var forwarded = header(Forwarded);
        var protocol = header(ForwardedProtocol);
        return (forwarded is not null || protocol is not null)
            && (forwarded is null || Every(forwarded, hop => hop.Split(';', StringSplitOptions.TrimEntries).Any(part => Is(part, "proto=https") || Is(part, "proto=\"https\""))))
            && (protocol is null || Every(protocol, hop => Is(hop, "https") || Is(hop, "wss")));
    }

    // Whether there are any hops in a header's list, and all of them pass.
    private static bool Every(string header, Predicate<string> passes)
    {
        var hops = header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return hops.Length > 0 && Array.TrueForAll(hops, passes);
    }

    private static bool Is(string text, string expected) => text.Equals(expected, StringComparison.OrdinalIgnoreCase);
}

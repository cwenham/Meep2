using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;

namespace Meep2.Mcp;

/// <summary>
/// Where the client whose call is being passed on is, as a pipeline has to be told it: every request to one comes from this
/// machine, so without this a client elsewhere would be sent what may go only to one here (sensitivity.md, Q1004).
/// </summary>
/// <remarks>
/// It says so with the headers a reverse proxy puts on a request, word for word, so a pipeline judges a client of the
/// gateway by the same rules as one that called it through that proxy.
/// </remarks>
public sealed class CallerPlace
{
    private static readonly AsyncLocal<CallerPlace?> Ambient = new();

    // The headers that show a proxy to a pipeline's Serve.MCP and Listen (sensitivity.md, Q967, Q1002). If they come to go
    // by others, add them here.
    private static readonly string[] ProxyHeaders = ["Forwarded", "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Real-IP", "Via"];

    private readonly (string Name, string?[] Values)[] _headers;

    private CallerPlace(params (string Name, string?[] Values)[] headers) => _headers = headers;

    /// <summary>On this machine, with no proxy between. A pipeline is told nothing, as when it's called directly.</summary>
    public static CallerPlace ThisMachine { get; } = new();

    /// <summary>Not known, which a pipeline takes as another machine, over a connection that isn't encrypted.</summary>
    public static CallerPlace Unknown { get; } = new(("Forwarded", ["for=unknown"])); // RFC 7239, section 6.2

    /// <summary>
    /// The place of the client whose call this is, for this asynchronous flow and what it starts. Set it in an async method,
    /// so that it lasts only as long as that does. Until it's set, it's <see cref="Unknown"/>.
    /// </summary>
    public static CallerPlace Current
    {
        get => Ambient.Value ?? Unknown;
        set => Ambient.Value = value;
    }

    /// <summary>
    /// Where a request to the gateway came from: this machine, unless a proxy here passed it on and says so. It copies what
    /// it needs, so it's still right once the request is over.
    /// </summary>
    public static CallerPlace Of(HttpContext http)
    {
        if (http.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
            return Unknown;
        var said = ProxyHeaders
            .Where(http.Request.Headers.ContainsKey)
            .Select(name => (name, http.Request.Headers[name].ToArray()))
            .ToArray();
        return said.Length == 0 ? ThisMachine : new CallerPlace(said);
    }

    /// <summary>Says where the client is on a request to a pipeline.</summary>
    internal void AddTo(HttpRequestHeaders headers)
    {
        foreach (var (name, values) in _headers)
            headers.TryAddWithoutValidation(name, values);
    }
}

/// <summary>Says on each request to a pipeline where the client it's made for is, since they all share one connection.</summary>
/// <param name="inner">What sends the request.</param>
internal sealed class TellsCallerPlace(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallerPlace.Current.AddTo(request.Headers);
        return base.SendAsync(request, cancellationToken);
    }
}

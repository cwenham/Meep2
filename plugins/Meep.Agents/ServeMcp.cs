using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep.Agents;

/// <summary>
/// Makes a pipeline an MCP server: it binds a loopback <see cref="HttpListener"/>, advertises the tools in a JSON file, and
/// turns each <c>tools/call</c> into an <see cref="McpCall"/> the pipeline answers with the ordinary <c>Send</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is the small stateless part of MCP over Streamable HTTP: <c>initialize</c>, <c>notifications/initialized</c>,
/// <c>ping</c>, <c>tools/list</c> and <c>tools/call</c>. The plugin can't assume ASP.NET Core is in every host, so it
/// uses <see cref="HttpListener"/> from the runtime rather than Kestrel (Q632). The official C# SDK is unnecessary here
/// and would add weight to a Pi that only exposes a sensor.
/// </para>
/// <para>
/// The arguments are untrusted: they can't choose a file or an endpoint with the pipeline's permissions. The server
/// binds loopback only, refuses browser <c>Origin</c> headers and a <c>Host</c> that isn't its own, and can require a
/// bearer token from the vault. TLS and remote clients are a reverse proxy's job in v1.
/// </para>
/// </remarks>
[Verb("Serve", Inflection = "MCP")]
[Role(VerbRole.Inlet)]
[Emits(typeof(McpCall))]
[RequiresPermission(MeepPermissions.NetworkListen)]
[ChecksPermission(MeepPermissions.NetworkListen, "the address it binds")]
[ChecksPermission(MeepPermissions.FilesRead, "its tools file, when tools= names one")]
[ChecksPermission(MeepPermissions.SecretsRead, "its token")]
[Untrusted]
public sealed class ServeMcp(ServeMcpParameters parameters) : ASource
{
    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var address = AddressOf(parameters.Url);
        context.DemandEndpoint(MeepPermissions.NetworkListen, null, address.Host, address.Port, writtenInFull: true);
        var tools = McpTools.Load(parameters, context, cancellationToken);

        SecretLease? token = null;
        if (!string.IsNullOrWhiteSpace(parameters.Token))
            token = await context.Secrets.GetAsync(parameters.Token, cancellationToken).ConfigureAwait(false);

        using var listener = new HttpListener();
        listener.Prefixes.Add(address.AbsoluteUri);
        try
        {
            listener.Start();
            context.Listening(address.AbsoluteUri);
            await AcceptAsync(listener, address, tools, token?.Text, context, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpListenerException exception)
        {
            throw new InvalidOperationException($"Serve.MCP couldn't listen on {address.AbsoluteUri}: {exception.Message}", exception);
        }
        finally
        {
            listener.Close();
            token?.Dispose();
            context.Listening(null);
        }
    }

    /// <summary>Accepts requests until the pipeline stops, with a cap on calls in flight rather than an unbounded queue.</summary>
    private async Task AcceptAsync(HttpListener listener, Uri address, McpTools tools, string? token, ModuleContext context, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(parameters.MaxInFlight);
        var running = new ConcurrentDictionary<long, Task>();
        long next = 0;
        using var stop = cancellationToken.Register(
            static state =>
            {
                try
                {
                    ((HttpListener)state!).Close();
                }
                catch (ObjectDisposedException)
                {
                    // Already closed.
                }
            },
            listener);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext http;
                try
                {
                    http = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is OperationCanceledException or HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                var id = Interlocked.Increment(ref next);
                var task = HandleAsync(http, address, tools, token, context, slots, cancellationToken);
                running[id] = task;
                _ = task.ContinueWith(
                    static (_, state) =>
                    {
                        var (tasks, key) = ((ConcurrentDictionary<long, Task>, long))state!;
                        tasks.TryRemove(key, out Task? _);
                    },
                    (running, id),
                    TaskScheduler.Default);
            }
        }
        finally
        {
            listener.Close();
            try
            {
                await Task.WhenAll(running.Values).ConfigureAwait(false);
            }
            catch
            {
                // A handler that got this far has already told its client or stopped with the pipeline.
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext http, Uri address, McpTools tools, string? token, ModuleContext context, SemaphoreSlim slots, CancellationToken stopping)
    {
        bool entered;
        try
        {
            entered = await slots.WaitAsync(0, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!entered)
        {
            await PlainAsync(http, 429, "Serve.MCP has too many calls in flight; try again shortly.").ConfigureAwait(false);
            return;
        }

        try
        {
            var request = http.Request;
            if (request.Url is null || !PathMatches(request.Url, address))
            {
                await PlainAsync(http, 404, "There is no MCP endpoint here.").ConfigureAwait(false);
                return;
            }
            if (!AllowedHost(request.UserHostName, address))
            {
                await PlainAsync(http, 403, "The Host header isn't the address Serve.MCP binds.").ConfigureAwait(false);
                return;
            }
            if (!string.IsNullOrEmpty(request.Headers["Origin"]))
            {
                await PlainAsync(http, 403, "Browser origins aren't allowed.").ConfigureAwait(false);
                return;
            }
            if (!string.Equals(request.HttpMethod, "POST", StringComparison.Ordinal))
            {
                http.Response.AddHeader("Allow", "POST");
                await PlainAsync(http, 405, "MCP requests must be POSTed.").ConfigureAwait(false);
                return;
            }
            if (!IsJson(request.ContentType))
            {
                await PlainAsync(http, 415, "MCP requests must be application/json.").ConfigureAwait(false);
                return;
            }
            if (token is not null && !Authorized(request, token))
            {
                http.Response.AddHeader("WWW-Authenticate", "Bearer");
                await PlainAsync(http, 401, "A valid bearer token is required.").ConfigureAwait(false);
                return;
            }

            using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            bodyTimeout.CancelAfter(parameters.Timeout);
            var body = await ReadBodyAsync(http, context, bodyTimeout.Token).ConfigureAwait(false);
            if (body is null)
                return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(parameters.Timeout);
            await RpcAsync(http, body, tools, context, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The body or the call timed out, or the pipeline is stopping. Don't leave the client waiting on a response.
            try
            {
                http.Response.Abort();
            }
            catch (Exception abort) when (abort is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Already gone.
            }
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException)
        {
            // The client went away, or the pipeline stopped with a request still open.
        }
        catch (Exception exception)
        {
            context.EmitError($"Serve.MCP couldn't answer a request: {exception.Message}", exception);
            try
            {
                await PlainAsync(http, 500, "Serve.MCP couldn't answer.").ConfigureAwait(false);
            }
            catch (Exception write) when (write is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The client is gone too.
            }
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task RpcAsync(HttpListenerContext http, byte[] body, McpTools tools, ModuleContext context, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            await JsonAsync(http, McpJson.Error(null, -32700, "The request isn't valid JSON."), context).ConfigureAwait(false);
            return;
        }

        using (document)
        {
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object)
            {
                await JsonAsync(http, McpJson.Error(null, -32600, "The request must be a JSON-RPC object."), context).ConfigureAwait(false);
                return;
            }

            var hasId = request.TryGetProperty("id", out var idElement);
            var id = hasId ? idElement.GetRawText() : "null";
            if (!request.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0"
                || !request.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            {
                await JsonAsync(http, McpJson.Error(hasId ? id : null, -32600, "The request must be JSON-RPC 2.0 with a method."), context).ConfigureAwait(false);
                return;
            }

            var method = methodElement.GetString()!;
            switch (method)
            {
                case "initialize" when !hasId:
                case "notifications/initialized":
                    await AcceptedAsync(http).ConfigureAwait(false);
                    return;

                case "initialize":
                    await JsonAsync(http, McpJson.Initialize(id, Negotiate(request), parameters.Name, VersionOf()), context).ConfigureAwait(false);
                    return;

                case "server/discover" when !hasId:
                    await AcceptedAsync(http).ConfigureAwait(false);
                    return;

                case "server/discover":
                    await JsonAsync(http, McpJson.Discover(id, parameters.Name, VersionOf()), context).ConfigureAwait(false);
                    return;

                case "ping" when !hasId:
                    await AcceptedAsync(http).ConfigureAwait(false);
                    return;

                case "ping":
                    await JsonAsync(http, McpJson.Empty(id), context).ConfigureAwait(false);
                    return;

                case "tools/list" when !hasId:
                    await AcceptedAsync(http).ConfigureAwait(false);
                    return;

                case "tools/list":
                    await JsonAsync(http, McpJson.Tools(id, tools.List), context).ConfigureAwait(false);
                    return;

                case "tools/call" when !hasId:
                    // A notification has no response to carry a result; don't start work nobody can hear.
                    await AcceptedAsync(http).ConfigureAwait(false);
                    return;

                case "tools/call":
                    await CallAsync(http, request, id, context, cancellationToken).ConfigureAwait(false);
                    return;

                default:
                    if (!hasId)
                    {
                        await AcceptedAsync(http).ConfigureAwait(false);
                        return;
                    }
                    await JsonAsync(http, McpJson.Error(id, -32601, $"The method '{method}' isn't supported."), context).ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task CallAsync(HttpListenerContext http, JsonElement request, string id, ModuleContext context, CancellationToken cancellationToken)
    {
        if (!request.TryGetProperty("params", out var parametersElement) || parametersElement.ValueKind != JsonValueKind.Object
            || !parametersElement.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { Length: > 0 } name)
        {
            await JsonAsync(http, McpJson.Error(id, -32602, "tools/call needs a params object with a tool name."), context).ConfigureAwait(false);
            return;
        }

        var arguments = "{}";
        if (parametersElement.TryGetProperty("arguments", out var argumentsElement) && argumentsElement.ValueKind != JsonValueKind.Null)
        {
            if (argumentsElement.ValueKind != JsonValueKind.Object)
            {
                await JsonAsync(http, McpJson.Error(id, -32602, "tools/call's arguments must be an object."), context).ConfigureAwait(false);
                return;
            }
            arguments = argumentsElement.GetRawText();
        }

        var lease = new McpCallLease(http, id, context);
        try
        {
            context.Emit(new McpCall(name, arguments, id), lease);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            await lease.ExpireAsync("the pipeline is stopping.").ConfigureAwait(false);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(parameters.Timeout);
        try
        {
            await lease.Closed.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await lease.ExpireAsync(cancellationToken.IsCancellationRequested
                ? "the pipeline is stopping."
                : "the pipeline didn't answer in time.").ConfigureAwait(false);
        }
    }

    private static async Task JsonAsync(HttpListenerContext http, byte[] body, ModuleContext context) =>
        await RespondAsync(http, 200, body, "application/json; charset=utf-8", context).ConfigureAwait(false);

    private static async Task PlainAsync(HttpListenerContext http, int status, string text) =>
        await RespondAsync(http, status, Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", context: null).ConfigureAwait(false);

    private static async Task AcceptedAsync(HttpListenerContext http) =>
        await RespondAsync(http, 202, null, null, context: null).ConfigureAwait(false);

    private static async Task RespondAsync(HttpListenerContext http, int status, byte[]? body, string? contentType, ModuleContext? context)
    {
        var response = http.Response;
        if (body is null)
        {
            try
            {
                response.StatusCode = status;
                response.ContentLength64 = 0;
                response.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed already.
            }
            return;
        }

        try
        {
            response.StatusCode = status;
            response.ContentType = contentType;
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body, CancellationToken.None).ConfigureAwait(false);
            context?.CountBytes(0, body.Length);
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client went away, or the response is already closed.
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed already.
            }
        }
    }

    private async Task<byte[]?> ReadBodyAsync(HttpListenerContext http, ModuleContext context, CancellationToken cancellationToken)
    {
        var request = http.Request;
        if (request.ContentLength64 > parameters.MaxRequestBytes)
        {
            await PlainAsync(http, 413, "The request is too large.").ConfigureAwait(false);
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long total = 0;
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > parameters.MaxRequestBytes)
            {
                await PlainAsync(http, 413, "The request is too large.").ConfigureAwait(false);
                return null;
            }
            buffer.Write(chunk, 0, read);
        }

        context.CountBytes(total, 0);
        return buffer.ToArray();
    }

    private static bool IsJson(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        var end = contentType.IndexOf(';');
        var mediaType = (end < 0 ? contentType : contentType[..end]).Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Authorized(HttpListenerRequest request, string token)
    {
        var header = request.Headers["Authorization"];
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        var supplied = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(token));
    }

    private static bool PathMatches(Uri request, Uri address) =>
        string.Equals(request.AbsolutePath.TrimEnd('/'), address.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);

    // Allow the address as written and the usual loopback spellings, with the same port. The Host header is what DNS
    // rebinding changes, so it must name the server we bound rather than any name that resolves here.
    private static bool AllowedHost(string? host, Uri address)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            address.Host,
            address.Authority,
            $"{address.Host}:{address.Port}",
        };
        if (address.IsLoopback)
        {
            foreach (var loopback in new[] { "localhost", "127.0.0.1", "[::1]", "::1" })
            {
                names.Add(loopback);
                names.Add($"{loopback}:{address.Port}");
            }
        }
        return names.Contains(host);
    }

    private static string VersionOf() => typeof(ServeMcp).Assembly.GetName().Version?.ToString() ?? "0.1.0";

    // An initialize client asks for a version. Echo the older ones we speak, and default to the latest one that still
    // uses initialize when it asks for something we don't know. A 2026-07-28 client uses server/discover instead.
    private static string Negotiate(JsonElement request)
    {
        if (request.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String)
        {
            var requested = version.GetString();
            if (requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" or "2026-07-28")
                return requested;
        }
        return "2025-11-25";
    }

    private static Uri AddressOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"Serve.MCP needs an http:// or https:// address, not '{url}'.");
        if (!uri.IsLoopback)
            throw new InvalidOperationException($"Serve.MCP binds loopback only, not '{url}'. Put a reverse proxy in front of it for remote clients.");
        if (uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("Serve.MCP uses http:// on loopback in v1; put a TLS proxy in front of it for HTTPS.");
        if (uri.Port is < 1 or > 65535)
            throw new InvalidOperationException($"Serve.MCP needs a port between 1 and 65535, not '{url}'.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException($"Serve.MCP's address can't have a user, query or fragment: '{url}'.");

        var path = uri.AbsolutePath;
        if (!path.EndsWith('/'))
            path += "/";
        return new UriBuilder(uri) { Path = path }.Uri;
    }
}

/// <summary>Parameters for <see cref="ServeMcp"/>.</summary>
public sealed record ServeMcpParameters
{
    /// <summary>The loopback address to listen on, such as <c>http://127.0.0.1:7301/mcp/</c>.</summary>
    [Positional]
    public required string Url { get; init; }

    /// <summary>The tools file's absolute path, a path under <c>root=</c>, or <c>json:</c> with the array inline.</summary>
    public required string Tools { get; init; }

    /// <summary>An absolute folder that a relative <c>tools=</c> path is under, since relative paths follow the working folder (Q647).</summary>
    public string? Root { get; init; }

    /// <summary>The vault secret to require as a bearer token; no token when unset.</summary>
    public string? Token { get; init; }

    /// <summary>How long a tool call may wait for the pipeline's answer; 30 seconds unless set.</summary>
    public TimeSpan Timeout
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Timeout), value, "It has to be more than zero.");
    } = TimeSpan.FromSeconds(30);

    /// <summary>The most calls in flight before new ones get 429; 32 unless set.</summary>
    public int MaxInFlight
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxInFlight), value, "It has to be more than zero.");
    } = 32;

    /// <summary>The most bytes a request may have; one mebibyte unless set.</summary>
    public long MaxRequestBytes
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxRequestBytes), value, "It has to be more than zero.");
    } = 1024 * 1024;

    /// <summary>The server name MCP clients see; Meep unless set.</summary>
    public string Name
    {
        get;
        init => field = !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("It can't be empty.", nameof(Name));
    } = "Meep";
}

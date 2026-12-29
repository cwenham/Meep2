using System.Buffers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Meep2.Daemon;

/// <summary>
/// The daemon's control socket: HTTP with JSON on a Unix domain socket, and with the settings' <c>listen</c>, on an
/// https:// address for clients on other machines too. It reads each request, asks <see cref="DaemonAccess"/> what the
/// client may do, by its credential and signature or, on the local socket alone, by who the system says it is, hands it
/// to the API, and writes back the answer, the events or the problem. <c>/ws</c> carries the same API both ways over a
/// WebSocket (<see cref="SocketSession"/>), for the client that signed its upgrade.
/// </summary>
/// <param name="access">What each client may do.</param>
/// <param name="route">The API, whether a request came by HTTP or over a WebSocket.</param>
/// <param name="stopping">Cancelled when the daemon stops, which ends WebSocket sessions.</param>
internal sealed class ControlSocket(DaemonAccess access, Func<ApiRequest, Task<ApiReply>> route, CancellationToken stopping) : IAsyncDisposable
{
    private const string PeerKey = "meep.peer";
    private const string ProcessKey = "meep.process";
    private const string LocalKey = "meep.local";

    /// <summary>The largest body a request to the control socket may have: 1 MiB, the same as a <c>/ws</c> frame.</summary>
    internal const int MaxBody = SocketSession.MaxFrame;

    /// <summary>
    /// The largest body a request to start a pipeline may have, from a client that may start one: enough for
    /// <see cref="DaemonApi.MaxPipelineText"/> however JSON escapes it, which can be six bytes for one (<c><</c> for
    /// <c>&lt;</c>), with room for the rest of the request.
    /// </summary>
    internal const int MaxStartBody = 6 * DaemonApi.MaxPipelineText + 64 * 1024;

    private WebApplication? _app;

    /// <summary>
    /// The daemon's ID, whose <see cref="Meep2.Modules.MeepInboxes"/> take WebSockets to <c>/meep/Inbox</c> from other
    /// daemons (meep-transport.md), or null if it takes none.
    /// </summary>
    public string? MeepHost { get; init; }

    /// <summary>The https:// address it listens on, once it has started, if its settings have one.</summary>
    public RemoteListener? Remote { get; private set; }

    // The SHA-256 of the remote listener's certificate, which a WebSocket's answer to a challenge covers there.
    private string? _binding;

    /// <summary>
    /// Makes ready to listen on <paramref name="socket"/>: someone else's daemon may be on it, or an old one may have
    /// left it behind.
    /// </summary>
    /// <exception cref="DaemonException">Another daemon is using the socket, or its path is too long.</exception>
    public static void Prepare(string socket)
    {
        var limit = OperatingSystem.IsLinux() ? 107 : 103;
        if (Encoding.UTF8.GetByteCount(socket) > limit)
            throw new DaemonException(0, $"The socket path {socket} is longer than the {limit} characters this system allows. Set MEEP_HOME to a shorter folder.");
        // A folder only you can open, so nobody else can reach the socket.
        Meep2.Shared.PrivateFolders.Create(Path.GetDirectoryName(socket)!);
        if (!File.Exists(socket))
            return;
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            probe.Connect(new UnixDomainSocketEndPoint(socket));
        }
        catch (SocketException)
        {
            File.Delete(socket); // left by a daemon that didn't stop cleanly
            return;
        }
        throw new DaemonException(0, $"A meep daemon is running already, on {socket}.");
    }

    /// <summary>
    /// Listens on <paramref name="socket"/>, which only its owner can open, and if <paramref name="remote"/> says, on an
    /// https:// address for clients with credentials.
    /// </summary>
    public async Task StartAsync(string socket, RemoteAccess? remote, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        var tls = remote is null ? null : RemoteListener.Of(remote, access.Gate);
        _binding = tls is null ? null : Meep2.SDK.Security.ConnectionChallenge.BindingOf(tls.Https.ServerCertificate);
        if (tls is not null)
            builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Bodies are kept small, as /ws frames are (S9). A client whose credential says it may start a pipeline may
            // send more, for that request; the route and signature are still checked before it is used (Q236).
            kestrel.Limits.MaxRequestBodySize = MaxBody;
            kestrel.ListenUnixSocket(socket, listen => listen.Use(next => connection =>
            {
                // Who's connecting, as the system tells it, for HandleAsync to decide what they may do.
                if (connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } peer)
                {
                    connection.Items[PeerKey] = PeerCredentials.UserOf(peer);
                    connection.Items[ProcessKey] = PeerCredentials.ProcessOf(peer);
                }
                connection.Items[LocalKey] = true;
                return next(connection);
            }));
            if (tls is not null)
                kestrel.Listen(tls.Endpoint, listen => listen.UseHttps(tls.Https));
        });
        _app = builder.Build();
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        _app.Run(HandleAsync);
        await _app.StartAsync(cancellationToken).ConfigureAwait(false);
        Remote = tls;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_app is null)
            return;
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A problem, as the API writes it.</summary>
    public static Action<Utf8JsonWriter> ProblemOf(DaemonException exception) =>
        writer => JsonSerializer.Serialize(writer, new Problem(exception.Message, exception.Details.Count > 0 ? exception.Details : null), DaemonJson.Default.Problem);

    private async Task HandleAsync(HttpContext context)
    {
        try
        {
            // Another daemon sending to a Listen "meep:///Inbox": it proves who it is by answering the Listen's challenge,
            // and has its own permissions, so it isn't a client of the API (Q453).
            if (context.Request.Path.StartsWithSegments("/meep", StringComparison.Ordinal) && Meep2.Modules.MeepInboxes.Of(MeepHost) is { } inboxes)
            {
                await inboxes.AcceptAsync(context, IsLocal(context) ? null : _binding).ConfigureAwait(false);
                return;
            }

            // A WebSocket opened without a signed upgrade, by anyone but the daemon's own user, is challenged once it's
            // open, so a client that can't sign an upgrade, such as a browser's page, can still prove who it is (Q326).
            if (context.Request.Path == "/ws" && context.WebSockets.IsWebSocketRequest
                && !context.Request.Headers.ContainsKey("Meep-Credential") && !DaemonAccess.IsOwner(IsLocal(context), PeerOf(context)))
            {
                await ChallengedSocketAsync(context).ConfigureAwait(false);
                return;
            }

            // Who's asking is checked as far as it can be without the body first (Q329), including whether its
            // credential says it may start a pipeline, which decides how large a body it may send. The signature,
            // which covers the body, is checked after.
            var mayStart = access.Admit(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), IsLocal(context), PeerOf(context));
            var body = await ReadBodyAsync(context, BodyLimit(context.Request, mayStart)).ConfigureAwait(false);
            using var grant = access.GrantOf(AsMessage(context, body), IsLocal(context), PeerOf(context));
            // A stream or socket opened with a credential ends when it's revoked or expires, as when the client goes (Q250).
            var aborted = context.RequestAborted;
            using var ending = grant.Revoked.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(aborted, grant.Revoked) : null;
            if (ending is not null)
                context.RequestAborted = ending.Token;
            try
            {
                if (context.Request.Path == "/ws")
                {
                    await SocketAsync(context, grant).ConfigureAwait(false);
                    return;
                }
                if (body is not null && Encoding.UTF8.GetByteCount(body) > MaxBody && !grant.Capabilities.HasFlag(Capabilities.Control))
                    throw new DaemonException(413, $"A request's body can be at most {MaxBody} bytes.");
                var request = RequestOf(context, body, grant);
                await ReplyAsync(context, await route(request).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client went away, or its credential was revoked.
            }
            finally
            {
                context.RequestAborted = aborted;
            }
        }
        catch (DaemonException exception)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = exception.Status;
                context.Response.ContentType = "application/json; charset=utf-8";
                await WriteAsync(context, ProblemOf(exception)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away.
        }
    }

    // The user the system says is on the other end of the connection, if it said.
    private static uint? PeerOf(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items is { } items && items.TryGetValue(PeerKey, out var value) ? value as uint? : null;

    // Where the request came from: the local socket, with the process at its other end, or an address on the network.
    private static ClientOrigin OriginOf(HttpContext context) =>
        !IsLocal(context) ? ClientOrigin.Remote(context.Connection.RemoteIpAddress)
        : ClientOrigin.Local(context.Features.Get<IConnectionItemsFeature>()?.Items is { } items && items.TryGetValue(ProcessKey, out var value) ? value as int? : null);

    // Whether the request came over the local socket, rather than from another machine.
    private static bool IsLocal(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items is { } items && items.ContainsKey(LocalKey);

    // The request as Verify sees one: its method, whole address, headers and body, for checking its signature.
    private static Meep2.Modules.HttpRequest AsMessage(HttpContext context, string? body)
    {
        var request = context.Request;
        var bytes = body is null ? default : (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(body);
        return new Meep2.Modules.HttpRequest
        {
            Method = request.Method,
            Url = Microsoft.AspNetCore.Http.Extensions.UriHelper.GetDisplayUrl(request),
            Path = request.Path.Value ?? "/",
            Query = request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.Ordinal),
            Headers = request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            Body = bytes,
            Text = body ?? "",
        };
    }

    private static async Task ReplyAsync(HttpContext context, ApiReply reply)
    {
        switch (reply)
        {
            case Answer answer:
                context.Response.StatusCode = answer.Status;
                if (answer.Body is not null)
                {
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await WriteAsync(context, answer.Body).ConfigureAwait(false);
                }
                break;
            case SubscribeReply:
                throw new DaemonException(400, "A subscription needs a WebSocket, so it can be changed as it goes. Connect to /ws and send {\"id\": 1, \"method\": \"POST\", \"path\": \"/subscribe\", \"json\": {…}}.");
            case Events events:
                await StartEventsAsync(context).ConfigureAwait(false);
                await foreach (var e in events.Stream(context.RequestAborted).ConfigureAwait(false))
                    await SendEventAsync(context, e).ConfigureAwait(false);
                break;
        }
    }

    // The most a request's body may be: more for starting a pipeline, but only for a client whose credential says it
    // may start one. A client that may not is refused once its signature and route are checked, and must not be able
    // to make the daemon read a larger body than any other request may have before that.
    private static int BodyLimit(HttpRequest request, bool mayStart) =>
        mayStart && HttpMethods.IsPost(request.Method) && request.Path == "/pipelines" ? MaxStartBody : MaxBody;

    // An HTTP request as the API sees it. Its body is JSON if it says so, and otherwise text.
    private static ApiRequest RequestOf(HttpContext context, string? body, AccessGrant grant)
    {
        var request = context.Request;
        var isJson = body is not null && request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true;
        return new ApiRequest(
            request.Method,
            request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray(),
            ApiRequest.QueryOf(request.Query),
            isJson ? null : body,
            isJson ? ParseJson(body!) : null,
            grant,
            OriginOf(context),
            context.RequestAborted);
    }

    // A request's body, up to limit bytes, or null if it has none.
    private static async Task<string?> ReadBodyAsync(HttpContext context, int limit)
    {
        var request = context.Request;
        if (request.ContentLength > limit)
            throw new DaemonException(413, $"A request's body can be at most {limit} bytes."); // before any of it is read
        if (limit != MaxBody && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = limit;
        if (!(request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0))
            return null;
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        try
        {
            return await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw new DaemonException(413, $"A request's body can be at most {limit} bytes.", innerException: exception);
        }
    }

    private static JsonElement ParseJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new DaemonException(400, $"That isn't JSON: {exception.Message}");
        }
    }

    // A WebSocket that carries the API both ways (Q108).
    private async Task SocketAsync(HttpContext context, AccessGrant grant)
    {
        if (!context.WebSockets.IsWebSocketRequest)
            throw new DaemonException(400, "/ws is a WebSocket. Connect to it with a WebSocket client, or use the HTTP API.");
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var why = () => grant.Revoked.IsCancellationRequested ? "Its credential was revoked, expired, or no longer holds what it was given." : stopping.IsCancellationRequested ? "The daemon is stopping." : "Goodbye.";
        await new SocketSession(socket, grant, OriginOf(context), route, ProblemOf).RunAsync(why, ending.Token).ConfigureAwait(false);
    }

    // A WebSocket whose client proves who it is by answering a challenge, its first message, before anything else.
    private async Task ChallengedSocketAsync(HttpContext context)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var nonce = access.Gate.Challenge();
        var binding = IsLocal(context) ? null : _binding;
        AccessGrant? grant = null;
        string? refusal;
        try
        {
            using var within = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            within.CancelAfter(TimeSpan.FromSeconds(30));
            await socket.SendAsync(Encoding.UTF8.GetBytes(Meep2.SDK.Security.ConnectionChallenge.ChallengeLine(nonce)), WebSocketMessageType.Text, endOfMessage: true, within.Token).ConfigureAwait(false);
            var answer = await ReceiveTextAsync(socket, within.Token).ConfigureAwait(false);
            if (answer is null)
            {
                refusal = "The challenge wasn't answered.";
            }
            else
            {
                try
                {
                    grant = access.GrantOfAnswer(nonce, answer, binding);
                    refusal = null;
                }
                catch (DaemonException exception)
                {
                    refusal = $"{exception.Message} {string.Join(" ", exception.Details)}";
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            refusal = "The challenge wasn't answered in time.";
        }
        if (grant is null)
        {
            access.Gate.ForgetChallenge(nonce);
            if (socket.State == WebSocketState.Open)
            {
                // A close reason can be at most 123 bytes.
                var reason = refusal!.Length <= 120 ? refusal : refusal[..117] + "…";
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }
        using (grant)
        {
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping, grant.Revoked);
            var why = () => grant.Revoked.IsCancellationRequested ? "Its credential was revoked, expired, or no longer holds what it was given." : stopping.IsCancellationRequested ? "The daemon is stopping." : "Goodbye.";
            await new SocketSession(socket, grant, OriginOf(context), route, ProblemOf).RunAsync(why, ending.Token).ConfigureAwait(false);
        }
    }

    // One text message from a WebSocket, up to 16 KiB, or null if it closed or sent something else first.
    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var count = 0;
        while (true)
        {
            if (count == buffer.Length)
                return null;
            var result = await socket.ReceiveAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
                return null;
            count += result.Count;
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(buffer, 0, count);
        }
    }

    private static async Task WriteAsync(HttpContext context, Action<Utf8JsonWriter> body)
    {
        var buffer = ScratchBuffer.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
                body(writer);
            await context.Response.Body.WriteAsync(buffer.WrittenMemory, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            ScratchBuffer.Return(buffer);
        }
    }

    private static async Task StartEventsAsync(HttpContext context)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    // One server-sent event, its data a line of JSON.
    private static async Task SendEventAsync(HttpContext context, ApiEvent e)
    {
        var buffer = ScratchBuffer.Rent();
        try
        {
            buffer.Write(Encoding.UTF8.GetBytes($"event: {e.Name}\ndata: "));
            using (var writer = new Utf8JsonWriter(buffer))
                e.Data(writer);
            buffer.Write("\n\n"u8);
            await context.Response.Body.WriteAsync(buffer.WrittenMemory, context.RequestAborted).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            ScratchBuffer.Return(buffer);
        }
    }
}

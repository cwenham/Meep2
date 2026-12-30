using Meep2.SDK.Messages;
using Meep2.Shared;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Meep2.Client;

/// <summary>
/// Talks to a Meep daemon, as the meep command does: through its local socket, or at an https:// address from another
/// machine. With a credential (<see cref="DaemonConnection.Credential"/>), it presents it and signs every request, and
/// a WebSocket's upgrade, with its key (phase 7).
/// </summary>
public sealed class DaemonClient : IDisposable
{
    private readonly SocketsHttpHandler _handler;
    private readonly HttpMessageHandler _sending;
    private readonly HttpClient _http;
    private readonly Uri _socketUri;

    /// <summary>Connects to the daemon on its local socket, as its own user, without a credential.</summary>
    public DaemonClient(string socketPath)
        : this(new DaemonConnection { Address = socketPath })
    {
    }

    /// <summary>Connects to the daemon as <paramref name="connection"/> says.</summary>
    public DaemonClient(DaemonConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Connection = connection;
        SocketPath = connection.Address;
        // A redirect isn't followed: it would take the credential, and a 307 the request's body too, to wherever it leads,
        // where the signature, made for this address, proves nothing (Q998).
        _handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        Uri baseAddress;
        if (connection.IsRemote)
        {
            baseAddress = new Uri(connection.Address.TrimEnd('/') + "/");
            _socketUri = new Uri(new UriBuilder(baseAddress) { Scheme = "wss" }.Uri, "ws");
            connection.ConfigureTls(_handler.SslOptions);
            _handler.Proxy = Meep2.Shared.ProxyToOthers.Usual;
            // Every address the name has is tried, the next a moment after the last, and the first to connect wins, so
            // an address that doesn't answer, such as an IPv6 link-local one a .local name often has first, can't hold
            // up a request until its signature is stale.
            _handler.ConnectCallback = async (context, cancellationToken) =>
                new NetworkStream(await Meep2.Shared.Racing.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false), ownsSocket: true);
        }
        else
        {
            var socketPath = connection.Address;
            // Every connection is to the socket, so with a proxy the daemon would be asked to be one.
            _handler.UseProxy = false;
            _handler.ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
            // localhost, which the daemon answers to, so a signature over the authority verifies.
            baseAddress = new Uri("http://localhost/");
            _socketUri = new Uri("ws://localhost/ws");
        }
        _sending = connection.Signing() is { } signing ? new SigningHandler(signing.Credential, signing.Signer) { InnerHandler = _handler } : _handler;
        _http = new HttpClient(_sending, disposeHandler: false) { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>How it connects.</summary>
    public DaemonConnection Connection { get; }

    /// <summary>The control socket, or the remote daemon's address.</summary>
    public string SocketPath { get; }

    /// <summary>The daemon, and what this client may do.</summary>
    public Task<DaemonInfo> InfoAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "", null, DaemonJson.Default.DaemonInfo, cancellationToken);

    /// <summary>
    /// The verbs the daemon's own build has, or with <paramref name="pipeline"/>, those that pipeline can use, its
    /// plugins' included: each inflection's parameters, message types and role, and where its class is written.
    /// </summary>
    public async Task<IReadOnlyList<VerbEntry>> VerbsAsync(string? pipeline = null, CancellationToken cancellationToken = default) =>
        (await SendAsync(HttpMethod.Get, pipeline is null ? "verbs" : $"verbs?pipeline={Uri.EscapeDataString(pipeline)}", null, DaemonJson.Default.VerbList, cancellationToken).ConfigureAwait(false)).Verbs;

    /// <summary>The pipeline servers a gateway can discover, with the vault secret names that open them.</summary>
    public Task<IReadOnlyList<ListenInfo>> McpAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "mcp", null, DaemonJson.Default.IReadOnlyListListenInfo, cancellationToken);

    /// <summary>Where the daemon takes clients from other machines, and the certificate it shows them.</summary>
    public Task<ListenerInfo> ListenerAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "listener", null, DaemonJson.Default.ListenerInfo, cancellationToken);

    /// <summary>Asks the daemon to load a pipeline file and start it. Returns once it's running.</summary>
    public Task<PipelineSummary> StartAsync(string path, bool developerMode = false, CancellationToken cancellationToken = default) =>
        StartAsync(path, developerMode, watch: false, cancellationToken);

    /// <summary>Asks the daemon to start a pipeline file, and if <paramref name="watch"/> is set, to reload it whenever the file changes.</summary>
    public Task<PipelineSummary> StartAsync(string path, bool developerMode, bool watch, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "pipelines", JsonContent.Create(new StartRequest(AddressFor(path), developerMode, watch), DaemonJson.Default.StartRequest), DaemonJson.Default.PipelineSummary, cancellationToken);

    /// <summary>Sends a pipeline's text for the daemon to start, as <c>meep start -</c> does with standard input (goal 7).</summary>
    public Task<PipelineSummary> StartTextAsync(string name, string text, bool developerMode = false, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "pipelines", JsonContent.Create(new StartRequest("", developerMode) { Text = text, Name = name }, DaemonJson.Default.StartRequest), DaemonJson.Default.PipelineSummary, cancellationToken);

    // A file's full path, since the daemon's working folder isn't this one; other addresses as they are.
    private static string AddressFor(string path) =>
        PipelineAddress.Parse(path) is { IsFile: true } file ? file.Location : path;

    /// <summary>The text a running pipeline runs from.</summary>
    public Task<SourceText> SourceAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"pipelines/{Uri.EscapeDataString(name)}/source", null, DaemonJson.Default.SourceText, cancellationToken);

    /// <summary>
    /// A pipeline's saved state, running or not, with each container's entries if <paramref name="entries"/> is set: those
    /// no more sensitive than <paramref name="reveal"/>, which the credential must hold <c>meep.sensitivity.reveal</c> for.
    /// </summary>
    public Task<StateDetail> StateAsync(string name, bool entries = false, Sensitivity reveal = Sensitivity.Unmarked, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"pipelines/{Uri.EscapeDataString(name)}/state{(entries ? $"?entries=true{Revealing(reveal)}" : "")}", null, DaemonJson.Default.StateDetail, cancellationToken);

    /// <summary>
    /// Forgets a pipeline's saved state; or one module's, by its number or verb; or, with <paramref name="removed"/>, only
    /// what's set aside from modules taken out of it. One running is started again.
    /// </summary>
    public Task<StateCleared> ClearStateAsync(string name, string? module = null, bool removed = false, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, $"pipelines/{Uri.EscapeDataString(name)}/state{(module is not null ? $"?module={Uri.EscapeDataString(module)}" : removed ? "?removed=true" : "")}", null, DaemonJson.Default.StateCleared, cancellationToken);

    /// <summary>
    /// Reads a running pipeline's file again and changes the pipeline to match, plugins included. It's refused if that
    /// would undo edits that aren't in the file yet, unless <paramref name="force"/> is set (Q120).
    /// </summary>
    public Task<ChangeResult> ReloadAsync(string name, bool force = false, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"pipelines/{Uri.EscapeDataString(name)}/reload{(force ? "?force=true" : "")}", null, DaemonJson.Default.ChangeResult, cancellationToken);

    /// <summary>Edits a running pipeline's text, changes the pipeline to match, and commits the text (Q32).</summary>
    public Task<ChangeResult> EditAsync(string name, EditRequest edits, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"pipelines/{Uri.EscapeDataString(name)}/edits", JsonContent.Create(edits, DaemonJson.Default.EditRequest), DaemonJson.Default.ChangeResult, cancellationToken);

    /// <summary>The pipelines running.</summary>
    public Task<IReadOnlyList<PipelineSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "pipelines", null, DaemonJson.Default.IReadOnlyListPipelineSummary, cancellationToken);

    /// <summary>A pipeline, with its modules' counts and its links' counts (<see cref="PipelineDetail.Links"/>).</summary>
    public Task<PipelineDetail> GetAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"pipelines/{Uri.EscapeDataString(name)}", null, DaemonJson.Default.PipelineDetail, cancellationToken);

    /// <summary>A pipeline as a graph: its modules, where each is written, and the links between them.</summary>
    public Task<PipelineGraph> GraphAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"pipelines/{Uri.EscapeDataString(name)}/graph", null, DaemonJson.Default.PipelineGraph, cancellationToken);

    /// <summary>
    /// Each change to a pipeline's graph as it happens, until the pipeline finishes or the token is
    /// cancelled. It listens to the stats stream, so it costs a stats event an hour besides.
    /// </summary>
    public async IAsyncEnumerable<GraphNotice> GraphChangesAsync(string name, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (kind, data) in EventsAsync($"pipelines/{Uri.EscapeDataString(name)}/stats?every=1h", cancellationToken).ConfigureAwait(false))
        {
            if (kind == "graph")
                yield return JsonSerializer.Deserialize(data, DaemonJson.Default.GraphNotice)!;
        }
    }

    /// <summary>Stops a pipeline, letting its messages finish. Returns once it has.</summary>
    public Task StopAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, $"pipelines/{Uri.EscapeDataString(name)}", null, cancellationToken);

    /// <summary>The Raft group the daemon is in (raft.md).</summary>
    public Task<RaftStatus> RaftStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "raft", null, DaemonJson.Default.RaftStatus, cancellationToken);

    /// <summary>Makes a Raft group of one: the daemon.</summary>
    public Task<RaftStatus> RaftInitAsync(RaftInitRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "raft/init", JsonContent.Create(request, DaemonJson.Default.RaftInitRequest), DaemonJson.Default.RaftStatus, cancellationToken);

    /// <summary>Adds a daemon to the group, waiting until it's a voter or witness.</summary>
    public Task<RaftChange> RaftAddAsync(RaftAddRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "raft/members", JsonContent.Create(request, DaemonJson.Default.RaftAddRequest), DaemonJson.Default.RaftChange, cancellationToken);

    /// <summary>Hands leadership to a voter; only the leader can.</summary>
    public Task<RaftChange> RaftLeadAsync(string member, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "raft/leader", JsonContent.Create(new RaftLeadRequest(member), DaemonJson.Default.RaftLeadRequest), DaemonJson.Default.RaftChange, cancellationToken);

    /// <summary>Removes a member from the group.</summary>
    public Task<RaftChange> RaftRemoveAsync(string member, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, $"raft/members/{Uri.EscapeDataString(member)}", null, DaemonJson.Default.RaftChange, cancellationToken);

    /// <summary>Writes a note to the group's log.</summary>
    public Task<RaftNote> RaftNoteAsync(string text, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "raft/notes", JsonContent.Create(new RaftNoteRequest(text), DaemonJson.Default.RaftNoteRequest), DaemonJson.Default.RaftNote, cancellationToken);

    /// <summary>
    /// Has the daemon read the marks on databases and files again, and say what they'd stop its running pipelines from doing
    /// (<c>meep mark</c>, sensitivity.md, Q937).
    /// </summary>
    public Task<IReadOnlyList<MarkEffects>> MarkEffectsAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "marks/effects", null, DaemonJson.Default.IReadOnlyListMarkEffects, cancellationToken);

    /// <summary>
    /// The daemon's state machines, or one model's (<c>meep machines</c>, Q561), with the names of those no more sensitive
    /// than <paramref name="reveal"/>, which the credential must hold <c>meep.sensitivity.reveal</c> for.
    /// </summary>
    public Task<MachineList> MachinesAsync(string? model = null, Sensitivity reveal = Sensitivity.Unmarked, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"machines?{(model is null ? "" : $"model={Uri.EscapeDataString(model)}")}{Revealing(reveal)}", null, DaemonJson.Default.MachineList, cancellationToken);

    /// <summary>Forgets a machine, or with no name, every machine of a model (<c>meep machines forget</c>).</summary>
    public Task<MachinesForgotten> ForgetMachinesAsync(string model, string? name = null, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, $"machines/{Uri.EscapeDataString(model)}{(name is null ? "" : "/" + Uri.EscapeDataString(name))}", null, DaemonJson.Default.MachinesForgotten, cancellationToken);

    /// <summary>The group's notes, as of an index the leader confirmed.</summary>
    public Task<RaftNotes> RaftNotesAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "raft/notes", null, DaemonJson.Default.RaftNotes, cancellationToken);

    /// <summary>Leaves the group, or with <paramref name="force"/>, forgets it without asking it.</summary>
    public Task<RaftChange> RaftLeaveAsync(bool force, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"raft/leave{(force ? "?force=true" : "")}", null, DaemonJson.Default.RaftChange, cancellationToken);

    /// <summary>Asks the daemon to stop its pipelines and then itself.</summary>
    public Task StopDaemonAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "stop", null, cancellationToken);

    /// <summary>Sends text into a module of a running pipeline, or JSON if <paramref name="json"/> is set.</summary>
    public Task<Injected> InjectAsync(string pipeline, string module, string content, bool json = false, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"pipelines/{Uri.EscapeDataString(pipeline)}/modules/{Uri.EscapeDataString(module)}/inject",
            new StringContent(content, Encoding.UTF8, json ? "application/json" : "text/plain"), DaemonJson.Default.Injected, cancellationToken);

    /// <summary>
    /// A pipeline's modules and counts, and its links' counts, every so often, until it finishes or the token is
    /// cancelled. The counts only go up, except when the pipeline restarts, so the difference between two is what
    /// happened between them.
    /// </summary>
    public async IAsyncEnumerable<PipelineDetail> WatchAsync(string name, TimeSpan every, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var milliseconds = (long)every.TotalMilliseconds;
        await foreach (var (kind, data) in EventsAsync($"pipelines/{Uri.EscapeDataString(name)}/stats?every={milliseconds}ms", cancellationToken).ConfigureAwait(false))
        {
            if (kind == "stats")
                yield return JsonSerializer.Deserialize(data, DaemonJson.Default.PipelineDetail)!;
        }
    }

    /// <summary>
    /// The messages passing a module, until the pipeline finishes or the token is cancelled, with a word if any are held
    /// back.
    /// </summary>
    public async IAsyncEnumerable<TapEvent> TapAsync(
        string pipeline, string module, TapRequest? request = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        request ??= new TapRequest();
        var query = new StringBuilder($"pipelines/{Uri.EscapeDataString(pipeline)}/modules/{Uri.EscapeDataString(module)}/tap?");
        if (request.Where is { } where)
            query.Append("where=").Append(Uri.EscapeDataString(where));
        if (request.Sample < 1)
            query.Append("&sample=").Append(request.Sample.ToString(System.Globalization.CultureInfo.InvariantCulture));
        query.Append(Revealing(request.Reveal));
        await foreach (var (kind, data) in EventsAsync(query.ToString(), cancellationToken).ConfigureAwait(false))
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (kind == "message")
                yield return new TappedMessage(root.GetProperty("message").Clone(), root.GetProperty("dropped").GetInt64(), root.GetProperty("withheld").GetInt64());
            else if (kind == "withheld")
                yield return new TapNotice(root.GetProperty("reason").GetString() ?? "");
        }
    }

    // What asks a request to reveal messages up to a level, after whatever else its address asks.
    private static string Revealing(Sensitivity reveal) => reveal > Sensitivity.Unmarked ? $"&reveal={SensitivityLevels.NameOf(reveal)}" : "";

    /// <summary>
    /// Opens a WebSocket that carries the whole API, both ways (Q108). Requests and replies are JSON frames, as
    /// <see cref="DaemonSocket"/> describes.
    /// </summary>
    public async Task<DaemonSocket> OpenSocketAsync(CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();
        var answering = Connection.AnswerChallenge && Connection.Signing() is not null;
        try
        {
            // Through the signing handler, so the upgrade presents the credential and is signed, unless the socket is to
            // answer a challenge instead (Q326).
            using var invoker = new HttpMessageInvoker(answering ? _handler : _sending, disposeHandler: false);
            await Meep2.Shared.WebSocketHandshake.ConnectAsync(socket, _socketUri, invoker, cancellationToken).ConfigureAwait(false);
            if (answering)
                await AnswerAsync(socket, cancellationToken).ConfigureAwait(false);
            return new DaemonSocket(socket);
        }
        catch (Meep2.Shared.RedirectedException exception)
        {
            socket.Dispose();
            throw Redirected(exception.Status, exception.To, exception);
        }
        catch (WebSocketException exception)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            throw status == 0
                ? NoDaemon(exception)
                : new DaemonException(status, $"The daemon refused the WebSocket with {status}. {(status is 401 or 403 ? "Your credential, or your user, may not use it." : "")}".TrimEnd(), innerException: exception);
        }
    }

    private DaemonException Redirected(int status, string to, Exception? cause = null) =>
        new(status, $"{SocketPath} redirected this to {to}, which isn't followed: what you ask, and your credential, go only to the address you gave.", innerException: cause);

    // Answers the daemon's challenge, the socket's first message, with the credential.
    private async Task AnswerAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new DaemonException(401, $"The daemon closed the WebSocket before challenging it: {socket.CloseStatusDescription}");
            count += result.Count;
        }
        while (!result.EndOfMessage && count < buffer.Length);
        if (!Meep2.SDK.Security.ConnectionChallenge.TryReadChallenge(Encoding.UTF8.GetString(buffer, 0, count), out var nonce))
            throw new DaemonException(400, "The daemon's first message on the WebSocket wasn't a challenge.");
        var (credential, signer) = Connection.Signing()!.Value;
        var address = _socketUri.OriginalString;
        var signed = Meep2.SDK.Security.ConnectionChallenge.SignedData(nonce, address, Meep2.SDK.Security.ConnectionChallenge.BindingOf(Connection.IsRemote ? Connection.ServerCertificate : null));
        var signature = await signer.SignAsync(signed, Meep2.SDK.Security.ConnectionChallenge.Namespace, cancellationToken).ConfigureAwait(false);
        var answer = Meep2.SDK.Security.ConnectionChallenge.AnswerLine(address, credential, signature.ToBinary());
        await socket.SendAsync(Encoding.UTF8.GetBytes(answer), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The message for a daemon that isn't there, saying how to start one.</summary>
    public DaemonException NoDaemon(Exception? cause = null) => Connection.IsRemote
        ? new(0, $"No meep daemon answered at {SocketPath}: {cause?.InnerException?.Message ?? cause?.Message ?? "it didn't answer"}", innerException: cause)
        : new(0, $"""
        No meep daemon is running on {SocketPath}.
        Start one in a terminal of its own with:  meep daemon
        Or set it up to start when you log in:    meep daemon install
        """, innerException: cause);

    /// <inheritdoc/>
    public void Dispose()
    {
        _http.Dispose();
        if (!ReferenceEquals(_sending, _handler))
            _sending.Dispose();
        _handler.Dispose();
        Connection.Dispose();
    }

    // Server-sent events: each is an event line and a data line of JSON, ending with a blank line.
    private async IAsyncEnumerable<(string Kind, string Data)> EventsAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendRawAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var kind = "message";
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal))
                kind = line["event: ".Length..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
                yield return (kind, line["data: ".Length..]);
            else if (line.Length == 0)
                kind = "message";
            if (kind == "end")
                yield break;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await SendRawAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(type, cancellationToken).ConfigureAwait(false)
            ?? throw new DaemonException((int)response.StatusCode, "The daemon's answer was empty.");
    }

    private async Task SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await SendRawAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
    }

    // Sends a request, turning a refusal into a DaemonException that says why.
    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        // A large body waits for the daemon to say it will take it, so a refusal (413) arrives as an answer rather than
        // as a connection closed in the middle of sending.
        if (request.Content?.Headers.ContentLength > 64 * 1024)
            request.Headers.ExpectContinue = true;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (Connection.IsRemote && WhyTlsFailed(exception) is { } why)
        {
            throw new DaemonException(0, why, innerException: exception);
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException or IOException || exception.HttpRequestError == HttpRequestError.ResponseEnded)
        {
            throw NoDaemon(exception);
        }
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            if (Meep2.Shared.Redirects.WhereTo(response.StatusCode, request.RequestUri!, response.Headers.Location?.OriginalString) is { } to)
                throw Redirected((int)response.StatusCode, to);
            Problem? problem = null;
            try
            {
                problem = await response.Content.ReadFromJsonAsync(DaemonJson.Default.Problem, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                // Not one of the daemon's own answers.
            }
            throw new DaemonException((int)response.StatusCode, problem?.Error ?? $"The daemon answered {(int)response.StatusCode} {response.ReasonPhrase}.", problem?.Details);
        }
    }

    // Why a remote daemon's TLS handshake failed, in words, or null if it didn't fail there.
    private string? WhyTlsFailed(HttpRequestException exception)
    {
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError || exception.InnerException is System.Security.Authentication.AuthenticationException)
        {
            return Connection.ClientCertificate is null
                ? $"The TLS handshake with {SocketPath} failed: its certificate isn't one this client trusts (set MEEP_DAEMON_CA to its authority), or it needs a client certificate (MEEP_CLIENT_CERTIFICATE)."
                : $"The TLS handshake with {SocketPath} failed: its certificate isn't one this client trusts (set MEEP_DAEMON_CA to its authority), or it doesn't accept the client certificate {Connection.ClientCertificate}, which must come from a root in its trust store.";
        }
        if ((exception.HttpRequestError == HttpRequestError.ResponseEnded || exception.InnerException is IOException { InnerException: not SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.TimedOut } })
            && Connection.ClientCertificate is null)
            return $"{SocketPath} closed the connection before answering, as a daemon does that needs a client certificate. Set MEEP_CLIENT_CERTIFICATE, and MEEP_CLIENT_KEY if its key is apart.";
        return null;
    }
}

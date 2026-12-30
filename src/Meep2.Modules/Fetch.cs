using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Fetch's HTTP inflection: fetches a web address for each message it receives, and emits the response as
/// <see cref="HttpResponse"/>. In Meeplang: <c>Fetch "https://api.example.com/stops/{msg.StopId}"</c>.
/// </summary>
/// <remarks>
/// A status that isn't a success becomes an <see cref="HttpErrorMessage"/>. A network failure, a timeout, or a body
/// over the size limit becomes an <see cref="ErrorMessage"/>. The body is read into memory.
/// </remarks>
[Verb("Fetch", Inflection = "HTTP")]
[StubbedWhenDry(DryRun.All)]
[Untrusted]
[ChecksPermission(MeepPermissions.NetworkSend, "the host and port it fetches from, and each redirect's")]
[Emits(typeof(HttpResponse))]
public sealed class HttpFetch(FetchParameters parameters) : AInflection<Message>, IChosenByParameters<FetchParameters>, IHasExit<FetchParameters>, ISendsTo, IDryTarget
{
    /// <inheritdoc/>
    public Computed<string> Address => parameters.Url;

    /// <summary>The address it would have fetched, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) => MessageAddress.For(parameters.Url, message).DryWeb("Fetch.HTTP", message, context);

    /// <summary>
    /// Wherever it fetches from, if the address was worked out from the message: that tells the other end something of it.
    /// One that may turn out to be a file's may let nothing out.
    /// </summary>
    public static Exit ExitWith(FetchParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Url.ReadsMessage
            ? Exit.To(parameters.Url) with { MayBeNone = !parameters.Url.WrittenStart.Contains("://", StringComparison.Ordinal) }
            : Exit.None;
    }

    /// <summary>Takes http and https addresses.</summary>
    public static string? WhyNot(FetchParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Root is not null)
            return "reads files only when root= is set";
        var url = parameters.Url.Evaluate(message);
        return Addresses.IsWeb(url, out _) ? null : $"needs an http or https address, not {url}";
    }

    // One client for every Fetch, so connections are shared and pooled. Each request sets its own timeout.
    internal static readonly HttpClient Client = CreateClient(NetworkReach.Any);

    // Clients for requests that may reach only public, or only private, addresses (Q313), each with a pool of its own.
    private static readonly HttpClient s_publicClient = CreateClient(NetworkReach.Public);
    private static readonly HttpClient s_privateClient = CreateClient(NetworkReach.Private);

    /// <summary>The client for requests that may reach <paramref name="reach"/>.</summary>
    internal static HttpClient ClientFor(NetworkReach reach) => reach switch
    {
        NetworkReach.Public => s_publicClient,
        NetworkReach.Private => s_privateClient,
        _ => Client,
    };

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (AddressFor(message, context, out var uri) is not { } address)
            return;
        var url = address.Text;
        var checkedAddress = CheckedAddress.Check(uri!, address, message, context);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(parameters.Timeout);
        HttpResponseMessage? response = null;
        HttpResponseMessage? answer = null; // kept when the lease takes the response, for counting a failure after
        var endpoint = Peers.EndpointOf(uri!);
        var tally = endpoint is null ? Tally.None : context.Destination(endpoint);
        try
        {
            var reached = await SendAsync(HttpMethod.Get, checkedAddress, null, HttpCompletionOption.ResponseHeadersRead, context, message, timeout.Token).ConfigureAwait(false);
            response = answer = reached.Response;
            tally = reached.Counted(endpoint, tally, context);
            tally.Count(sent: 1, received: 1);
            tally.Status((int)response.StatusCode);
            if (parameters.Stream && response.IsSuccessStatusCode)
            {
                // From here the lease owns the response, and disposes it when it closes.
                var streamed = response;
                response = null;
                await EmitStreamedAsync(streamed, url, context, tally, timeout.Token).ConfigureAwait(false);
                return;
            }
            var body = await ReadBodyAsync(response.Content, url, parameters.MaxSize, timeout.Token).ConfigureAwait(false);
            context.CountBytes(body.Length, 0);
            tally.Count(bytesReceived: body.Length);
            context.Emit(MessageFor(url, response, body));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Failed(answer, tally);
            context.EmitError($"{url} didn't answer within {Describe(parameters.Timeout)}", safeText: SafeText.TimedOut(parameters.Timeout));
        }
        catch (HttpRequestException exception) when (Reaching.Refusal(exception) is { } denied)
        {
            Failed(answer, tally);
            throw denied;
        }
        catch (HttpRequestException exception)
        {
            Failed(answer, tally);
            context.EmitError($"Couldn't fetch {url}: {exception.Message}", exception, SafeText.Of(exception));
        }
        catch (TooLargeException exception)
        {
            Failed(answer, tally);
            context.EmitError(exception.Message, exception, TooLargeException.SafeReason);
        }
        finally
        {
            response?.Dispose();
        }
    }

    // The address worked out for a message, if it's one on the web. Null, having emitted why, if it isn't.
    private MessageAddress? AddressFor(Message message, ModuleContext context, out Uri? uri)
    {
        uri = null;
        MessageAddress address;
        try
        {
            address = MessageAddress.For(parameters.Url, message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return null;
        }
        if (Addresses.IsWeb(address.Text, out uri))
            return address;
        context.EmitError($"Fetch.HTTP needs an http or https address, not {address.Text}");
        return null;
    }

    /// <summary>The most redirects followed for one request, as <see cref="HttpClientHandler"/> follows by default.</summary>
    private const int MaxRedirects = 50;

    /// <summary>
    /// Sends a request, saying where it comes from (<see cref="MeepHosts.Mark"/>), and follows redirects itself, as
    /// <see cref="HttpClient"/> would (Q217): to http or https, never from https to http, a POST becoming a GET after
    /// 301, 302 or 300, and anything but a HEAD after 303, and the body sent again after 307 or 308, unless it was
    /// streamed. A redirect to another host or port asks it whether it's Meep, and never gives it the origin. Each
    /// redirect must lead somewhere <paramref name="message"/> may send to (<c>meep.network.send</c>,
    /// <see cref="CheckedAddress.Redirected"/>), as the first address must, which the caller checks before preparing a body.
    /// </summary>
    /// <param name="method">GET or POST.</param>
    /// <param name="address">Where to, checked.</param>
    /// <param name="content">The body, or null; the caller disposes it.</param>
    /// <param name="completion">Whether to wait for the whole response, or only its headers.</param>
    /// <param name="context">The module sending it, for where it comes from.</param>
    /// <param name="message">The message it's sent for, whose credentials each redirect is checked against.</param>
    /// <param name="cancellationToken">Gives up.</param>
    /// <param name="sending">Told the bytes of a body each time one is sent, for counting.</param>
    internal static async Task<Reached> SendAsync(HttpMethod method, CheckedAddress address, HttpContent? content, HttpCompletionOption completion, ModuleContext context, Message message, CancellationToken cancellationToken, Action<long>? sending = null)
    {
        var uri = address.Address;
        var first = Peers.EndpointOf(uri);
        var endpoint = first;
        for (var hop = 0; ; hop++)
        {
            // Not disposed: that would dispose the body, which a 307 or 308 sends again. The caller disposes it.
            var request = new HttpRequestMessage(method, uri) { Content = content };
            var marked = MeepHosts.Mark(request.Headers, endpoint, uri, context, ask: endpoint != first);
            var response = await ClientFor(address.Reach).SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            if (content is not null && content is not StreamContent)
                sending?.Invoke(content.Headers.ContentLength ?? 0);
            var id = MeepHosts.Answered(endpoint, response.Headers, marked);
            var status = (int)response.StatusCode;
            if (hop >= MaxRedirects || RedirectOf(response, uri) is not { } next || (status is 307 or 308 && content is StreamContent))
                return new Reached(response, endpoint, id);
            if ((status is 300 or 301 or 302 && method == HttpMethod.Post) || (status == 303 && method != HttpMethod.Get && method != HttpMethod.Head))
            {
                method = HttpMethod.Get;
                content = null;
            }
            response.Dispose();
            address = address.Redirected(next, message, context);
            uri = next;
            endpoint = Peers.EndpointOf(next);
        }
    }

    // Where a redirect leads, or null for a response that isn't one this follows.
    private static Uri? RedirectOf(HttpResponseMessage response, Uri from)
    {
        if ((int)response.StatusCode is not (300 or 301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
            return null;
        if (!location.IsAbsoluteUri)
            location = new Uri(from, location);
        if (location.Scheme is not ("http" or "https") || (from.Scheme == "https" && location.Scheme == "http"))
            return null;
        return location;
    }

    /// <summary>The response a request came to, after any redirects: where, and the Meep host there, if it is one.</summary>
    internal readonly record struct Reached(HttpResponseMessage Response, string? Endpoint, string? MeepId)
    {
        /// <summary>
        /// The counts for where it came to, knowing whether it's Meep there: <paramref name="tally"/>, for
        /// <paramref name="asked"/>, unless a redirect led somewhere else (Q217).
        /// </summary>
        public Tally Counted(string? asked, Tally tally, ModuleContext context)
        {
            if (Endpoint != asked)
                tally = Endpoint is null ? Tally.None : context.Destination(Endpoint);
            tally.Meep(MeepId);
            return tally;
        }
    }

    // A request that failed: one sent, and one failed, unless an answer had been counted already, as failed or rejected.
    internal static void Failed(HttpResponseMessage? answered, Tally tally) =>
        tally.Count(sent: answered is null ? 1 : 0, failed: answered is null || (int)answered.StatusCode < 400 ? 1 : 0);

    // Emits the response with its body unread. A lease keeps the response open until the body has been read and
    // every message made from this one has left the pipeline.
    private static async Task EmitStreamedAsync(HttpResponseMessage response, string url, ModuleContext context, Tally tally, CancellationToken cancellationToken)
    {
        var lease = new OpenResponse(response);
        Stream body;
        try
        {
            body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await lease.CloseAsync().ConfigureAwait(false);
            throw;
        }
        context.Emit(
            new HttpResponse
            {
                Url = url,
                StatusCode = (int)response.StatusCode,
                ReasonPhrase = response.ReasonPhrase,
                ContentType = response.Content.Headers.ContentType?.MediaType,
                Headers = Headers(response),
                Body = default,
                Text = "",
                Streamed = new StreamedBody(new CountingStream(body, (received, sent) =>
                {
                    context.CountBytes(received, sent);
                    tally.Count(bytesReceived: received, bytesSent: sent);
                }), "response body"),
            },
            lease);
    }

    internal static async Task<byte[]> ReadBodyAsync(HttpContent content, string url, long limit, CancellationToken cancellationToken)
    {
        var length = content.Headers.ContentLength;
        if (length > limit)
            throw new TooLargeException($"{url} sent {length} bytes, over the limit of {limit}");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // The chunk is rented, and only copied from, so nothing keeps it once it's returned; the body is a new array.
        var chunk = ArrayPool<byte>.Shared.Rent(length is { } known ? (int)Math.Clamp(known, 1, ChunkSize) : ChunkSize);
        try
        {
            using var buffer = new MemoryStream(length is { } expected ? (int)Math.Min(expected, int.MaxValue) : 0);
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                    throw new TooLargeException($"{url} sent more than the limit of {limit} bytes");
                buffer.Write(chunk, 0, read);
            }
            return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    // The most read at once from a response's body.
    private const int ChunkSize = 81920;

    /// <summary>
    /// A response read in full, as a message: an <see cref="HttpResponse"/> for a success, or else an
    /// <see cref="HttpErrorMessage"/> with the body as its text.
    /// </summary>
    internal static Message MessageFor(string url, HttpResponseMessage response, byte[] body)
    {
        var text = Decode(body, response.Content.Headers.ContentType);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            return new HttpErrorMessage
            {
                Error = $"{url} answered {status} {response.ReasonPhrase}".TrimEnd(),
                SafeText = SafeText.Answered(status),
                Url = url,
                StatusCode = status,
                Text = text,
            };
        }
        return new HttpResponse
        {
            Url = url,
            StatusCode = status,
            ReasonPhrase = response.ReasonPhrase,
            ContentType = response.Content.Headers.ContentType?.MediaType,
            Headers = Headers(response),
            Body = body,
            Text = text,
        };
    }

    internal static string Decode(byte[] body, MediaTypeHeaderValue? contentType)
    {
        var encoding = Encoding.UTF8;
        if (contentType?.CharSet is { Length: > 0 } charset)
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
                // An unknown character set: fall back to UTF-8.
            }
        }
        return encoding.GetString(body);
    }

    internal static Dictionary<string, string> Headers(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            headers[name] = string.Join(", ", values);
        return headers;
    }

    internal static string Describe(TimeSpan time) => DurationText.Write(time);

    private static HttpClient CreateClient(NetworkReach reach)
    {
        var handler = Reaching.Handler(reach);
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        handler.AutomaticDecompression = DecompressionMethods.All;
        // Followed in SendAsync instead, so origins don't go on to wherever a redirect leads (Q217).
        handler.AllowAutoRedirect = false;
        // Fetch and Send add traceparent themselves, naming their own span (MeepHosts.Mark). .NET's own would name
        // a span of its own that no collector receives, so the other host's spans would hang from nothing.
        handler.ActivityHeadersPropagator = System.Diagnostics.DistributedContextPropagator.CreateNoOutputPropagator();
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Meep2", "1.0"));
        return client;
    }

    internal sealed class TooLargeException(string message) : Exception(message)
    {
        /// <summary>What can be said of it without the address.</summary>
        public const string SafeReason = "The answer was over the size limit.";
    }
}

/// <summary>
/// Fetch's File inflection: reads a file for each message it receives, and emits it as <see cref="FileText"/>.
/// In Meeplang: <c>Fetch "~/config/stops.json"</c> or <c>Fetch "file:///var/data/stops.json"</c>.
/// </summary>
/// <remarks>
/// A path without a scheme is read as a file: <c>~</c> is the home folder, and other relative paths start from the
/// current folder, or from <c>root=</c>. A file that's missing, unreadable or over the size limit becomes an
/// <see cref="ErrorMessage"/>. What a <c>{msg…}</c> hole gives can't make the path absolute, start it with <c>~</c>
/// or climb out with <c>..</c>, unless <c>any-path=true</c>.
/// </remarks>
[Verb("Fetch", Inflection = "File")]
[StubbedWhenDry(DryRun.All)]
[ChecksPermission(MeepPermissions.FilesRead, "each file it reads")]
[Emits(typeof(FileText))]
public sealed class FileFetch(FetchParameters parameters) : AInflection<Message>, IChosenByParameters<FetchParameters>, IReadsFiles<FetchParameters>, IDryTarget
{
    /// <summary>The file its address names, or the folder it's in, as far as the line says.</summary>
    public static FilePlace FilesWith(FetchParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var written = parameters.Url.WrittenStart;
        if (!written.Contains("://", StringComparison.Ordinal))
            return FilePlace.Of(parameters.Url, parameters.Root);
        return Addresses.FilePath(written) is not { } path ? FilePlace.Unknown
            : parameters.Url.ReadsMessage ? FilePlace.StartingWith(path) : FilePlace.Of(path);
    }

    /// <summary>The file it would have read, with <c>root=</c> and <c>~</c> applied, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context)
    {
        var address = parameters.Url.Evaluate(message);
        if (Addresses.FilePath(address) is null)
            return new DryAction(address) { Refused = $"Fetch.File needs a file path or a file:// address, not {address}" };
        return MessagePath.Dry(() => MessagePath.For(parameters.Url, message, parameters.Root, parameters.AnyPath), file => file.Demand(MeepPermissions.FilesRead, message, context));
    }

    /// <summary>Takes file paths and file:// addresses, and doesn't stream.</summary>
    public static string? WhyNot(FetchParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Stream)
            return "doesn't stream, so leave out stream=true";
        var address = parameters.Url.Evaluate(message);
        return Addresses.FilePath(address) is null ? $"needs a file path or a file:// address, not {address}" : null;
    }

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<TextPiece> pieces;
        try
        {
            pieces = parameters.Url.Pieces(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        var address = pieces.Joined();
        if (Addresses.FilePath(address) is null)
        {
            context.EmitError($"Fetch.File needs a file path or a file:// address, not {address}");
            return;
        }

        string path;
        try
        {
            path = Paths.Resolve(pieces, parameters.Root, parameters.AnyPath);
        }
        catch (PathRefusedException exception)
        {
            context.EmitError($"Fetch refused a path: {exception.Message}", exception);
            return;
        }
        context.DemandFile(MeepPermissions.FilesRead, message, path, writtenInFull: pieces.WrittenInFull());
        await ReadAsync(path, parameters.MaxSize, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a file whose path has been checked, and emits it, or an error saying why it can't be read.</summary>
    internal static async ValueTask ReadAsync(string path, long maxSize, ModuleContext context, CancellationToken cancellationToken)
    {
        try
        {
            // Checked before opening, since opening a named pipe waits for a writer, and again once it's open, in case
            // the path was changed in between.
            if (File.Exists(path) && !FileKinds.IsRegular(path))
            {
                context.EmitError($"{path} isn't a regular file, such as a device or a named pipe, so it isn't read", safeText: "It isn't a regular file.");
                return;
            }
            var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.Asynchronous });
            await using (stream.ConfigureAwait(false))
            {
                if (!FileKinds.IsRegular(stream.SafeFileHandle))
                {
                    context.EmitError($"{path} isn't a regular file, such as a device or a named pipe, so it isn't read", safeText: "It isn't a regular file.");
                    return;
                }
                if (stream.Length > maxSize)
                {
                    context.EmitError($"{path} is {stream.Length} bytes, over the limit of {maxSize}", safeText: "The file is over the size limit.");
                    return;
                }
                // Read to its end, within the limit, rather than trusting the length: a file can grow while it's read.
                var bytes = await Bodies.ReadAsync(stream, declaredLength: -1, maxSize, cancellationToken).ConfigureAwait(false);
                context.Emit(new FileText(path, Bodies.Decode(bytes)));
            }
        }
        catch (BodyTooLargeException)
        {
            context.EmitError($"{path} grew past the limit of {maxSize} bytes while it was read", safeText: "The file grew past the size limit while it was read.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            context.EmitError($"Couldn't read {path}: {exception.Message}", exception, SafeText.Of(exception));
        }
    }
}

/// <summary>
/// Fetch's Event inflection: reads the file a <see cref="FileEvent"/> says something happened to, and emits it as
/// <see cref="FileText"/>, for a <c>Fetch</c> with no address of its own. In Meeplang: <c>Watch "~/notes/**"</c> with
/// <c>Fetch</c> under it.
/// </summary>
/// <remarks>
/// It reads the path the event gives as it is, so it needs no <c>any-path=true</c>; <c>root=</c> still keeps it inside a
/// folder, and the event's own lineage must hold <c>meep.files.read</c> for the file. Nothing comes of a file that was
/// deleted, as there's nothing to read, and that isn't an error: <c>Watch existing=changed</c> would bring the deletion up
/// again at every start (changed.md, Q695).
/// </remarks>
[Verb("Fetch", Inflection = "Event")]
[StubbedWhenDry(DryRun.All)]
[ChecksPermission(MeepPermissions.FilesRead, "each file it reads")]
[Emits(typeof(FileText))]
public sealed class EventFetch(EventFetchParameters parameters) : AInflection<FileEvent>, IDryTarget
{
    /// <summary>The event's file, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        MessagePath.Dry(() => FileOf((FileEvent)message), file => file.Demand(MeepPermissions.FilesRead, message, context));

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(FileEvent message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message.IsDeleted)
            return;
        MessagePath file;
        try
        {
            file = FileOf(message);
        }
        catch (PathRefusedException exception)
        {
            context.EmitError($"Fetch refused a path: {exception.Message}", exception);
            return;
        }
        file.Demand(MeepPermissions.FilesRead, message, context);
        await FileFetch.ReadAsync(file.Path, parameters.MaxSize, context, cancellationToken).ConfigureAwait(false);
    }

    // The message chose the whole path, which it's checked as having done.
    private MessagePath FileOf(FileEvent message)
    {
        IReadOnlyList<TextPiece> pieces = [new TextPiece(message.Path, FromMessage: true)];
        return new MessagePath(Paths.Resolve(pieces, parameters.Root, anyPath: true), pieces);
    }
}

/// <summary>Parameters for Fetch's inflections that take an address, <see cref="HttpFetch"/> and <see cref="FileFetch"/>.</summary>
public sealed record FetchParameters
{
    /// <summary>The address to fetch, worked out for each message.</summary>
    [Positional]
    [FilePath(RelativeTo = nameof(Root))]
    public required Computed<string> Url { get; init; }

    /// <summary>How long to wait for the whole response. 100 seconds unless set.</summary>
    public TimeSpan Timeout
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Timeout), "The timeout must be longer than zero.");
    } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Leaves a successful response's body unread, for one module to read, such as Send passing it on to a client
    /// without holding it all in memory (Q51). The connection stays open until then. Only HTTP streams.
    /// </summary>
    public bool Stream { get; init; }

    /// <summary>The largest body to read, in bytes. 16 MiB unless set.</summary>
    public long MaxSize
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSize), "The size limit must be at least 1 byte.");
    } = 16 * 1024 * 1024;

    /// <summary>
    /// For files: a folder every path has to stay inside. Relative paths start from it, and a path that leads anywhere
    /// else becomes an error. With it set, this Fetch only reads files.
    /// </summary>
    [FilePath]
    public string? Root { get; init; }

    /// <summary>
    /// For files: lets a message choose any path, through a <c>{msg…}</c> hole: an absolute one, one starting with
    /// <c>~</c>, or one climbing out with <c>..</c>. Off unless set.
    /// </summary>
    public bool AnyPath { get; init; }
}

/// <summary>Parameters for <see cref="EventFetch"/>, which reads the file its message names.</summary>
public sealed record EventFetchParameters
{
    /// <summary>The largest file to read, in bytes. 16 MiB unless set.</summary>
    public long MaxSize
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSize), "The size limit must be at least 1 byte.");
    } = 16 * 1024 * 1024;

    /// <summary>A folder the file has to be inside. One anywhere else becomes an error.</summary>
    [FilePath]
    public string? Root { get; init; }
}

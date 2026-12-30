using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using Meep2.Codec;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Microsoft.AspNetCore.Http;

namespace Meep2.Modules;

/// <summary>
/// Listen's meep:// inflection: an inbox other daemons send messages to with <c>Send "meep://host/Inbox"</c>, each
/// arriving as the message that was sent, with as much of its family as travelled (meep-transport.md). In Meeplang:
/// <c>Listen "meep:///Frames"</c>, on the daemon's own <c>listen</c> address, or <c>Listen "meep://:7390/Frames"</c> on
/// a port of its own.
/// </summary>
/// <remarks>
/// <para>
/// Each connection is a WebSocket over TLS. The sender answers this Listen's challenge with its credential, which must
/// verify against this machine's trust store and hold <c>meep.peer.send</c> for the inbox; then this daemon answers the
/// sender's with its own peer identity (<c>meep trust peer</c>). Only then is anything else read (Q453).
/// </para>
/// <para>
/// Every message descends from this Listen's proof of the connection, so <c>Verify</c> without <c>from=</c> checks the
/// sending daemon's credential, and it's outside input, as from any Listen. Verifications made on the other daemon aren't
/// believed here; proofs of connections and TLS handshakes it saw are believed only if its credential holds
/// <c>meep.peer.vouch</c> (Q454).
/// </para>
/// <para>
/// That proof descends in turn from this pipeline's own credential, so a message may do here what one from any other
/// Listen may: run the pipeline's scripts and trigger what it names in full, but not choose a file or a host, or pass a
/// gate, unless <c>@trust</c> or a <c>Verify</c> says so (Q797).
/// </para>
/// <para>
/// Messages are taken once each: one whose ID this Listen has taken already, from any sender, is acknowledged and
/// dropped, as is one sent again after a reconnect. Each sender's come in the order it sent them, though that isn't
/// promised (Q456, Q460). One is acknowledged once this Listen has emitted it, which waits until the modules under it have room, so a slow
/// pipeline here slows the sender rather than losing messages (Q456–Q458). A message that arrives with no time left is
/// dropped. A deadline travels as the time it had left, so clocks that disagree don't change it, unless the sender's
/// <c>deadlines=</c> says otherwise (Q462).
/// </para>
/// </remarks>
[Verb("Listen", Inflection = "Meep")]
[ChecksPermission(MeepPermissions.NetworkListen, "its host and port, when it listens on a port of its own")]
[ChecksPermission(MeepPermissions.FilesRead, "its certificate and key, if it's given them")]
[Role(VerbRole.Inlet)]
[Untrusted]
[BringsFamily]
[Emits(typeof(Message))]
public sealed class MeepListen(MeepListenParameters parameters) : ASource, IChosenByParameters<MeepListenParameters>
{
    /// <summary>Takes meep:// addresses.</summary>
    public static string? WhyNot(MeepListenParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!MeepAddress.TryParse(parameters.Url, out var address, out var why))
            return why;
        if (address.Port is null && address.Host is not null)
            return $"listens on a port of its own only when its address gives one, as in meep://{address.Host}:7390/{address.Inbox}; without a host, meep:///{address.Inbox} takes the daemon's own address";
        if ((parameters.Certificate ?? parameters.Key) is not null && address.Port is null)
            return "takes a certificate only on a port of its own: on the daemon's address it uses the daemon's";
        return Certificates.WhyNot("a meep://", secure: parameters.Certificate is not null, parameters.Certificate, parameters.Key);
    }

    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (!MeepAddress.TryParse(parameters.Url, out var address, out var why))
            throw new InvalidOperationException($"Listen.Meep {why}");
        var sessions = new MeepSessions(parameters.Remember);
        IAsyncDisposable route;
        if (address.Port is { } port)
        {
            var host = address.Host ?? "0.0.0.0";
            var reach = context.DemandEndpoint(MeepPermissions.NetworkListen, null, host, port);
            var endpoint = new IPEndPoint(Listens.Within(await Endpoints.ResolveAsync(host, cancellationToken).ConfigureAwait(false), host, reach), port);
            var certificate = parameters.Certificate is { } file ? await CertificatePool.Shared.RentAsync(file, parameters.Key, context, cancellationToken).ConfigureAwait(false) : MeepCertificate.Rent();
            var binding = Proving.BindingOf(certificate.Certificate);
            route = await HttpServer.AddAsync(endpoint, certificate, MeepAddress.PathPrefix + address.Inbox,
                http => AcceptAsync(http, binding, address.Inbox, sessions, context, cancellationToken), cancellationToken, webSocket: true).ConfigureAwait(false);
            context.Listening($"{MeepAddress.Scheme}://{endpoint}/{address.Inbox}");
        }
        else
        {
            var inboxes = MeepInboxes.Of(context.HostId)
                ?? throw new InvalidOperationException($"Listen \"{parameters.Url}\" takes an inbox on its daemon's listen address, and this pipeline isn't run by a daemon with one. Give it a port of its own, as in meep://:7390/{address.Inbox}, or set listen in the daemon's settings.");
            route = inboxes.Add(address.Inbox, (http, binding) => AcceptAsync(http, binding, address.Inbox, sessions, context, cancellationToken));
            context.Listening($"{MeepAddress.Scheme}://{inboxes.Where}/{address.Inbox}");
        }
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            await route.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Takes one connection: the handshake, then each frame, until it closes.
    private async Task AcceptAsync(HttpContext http, string? binding, string inbox, MeepSessions sessions, ModuleContext context, CancellationToken cancellationToken)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = 400;
            return;
        }
        WebSocket socket;
        try
        {
            socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = http.WebSockets.WebSocketRequestedProtocols.Contains(MeepWire.Subprotocol) ? MeepWire.Subprotocol : null,
                KeepAliveInterval = parameters.Ping,
                KeepAliveTimeout = parameters.Ping > TimeSpan.Zero ? parameters.Ping : Timeout.InfiniteTimeSpan,
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or InvalidOperationException)
        {
            return; // the other end went away mid-handshake
        }
        using (socket)
        {
            var remote = http.Connection.RemoteIpAddress is { } ip ? new IPEndPoint(ip, http.Connection.RemotePort).ToString() : "another daemon";
            var client = http.Connection.RemoteIpAddress is { } address ? Peers.ClientOf(address) : "unknown";
            var connection = new MeepInboxConnection(socket, inbox, binding, remote, client, parameters, sessions, context);
            await connection.ServeAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Parameters for <see cref="MeepListen"/>.</summary>
public sealed record MeepListenParameters : ILosslessParameters
{
    /// <summary>
    /// The inbox: <c>meep:///Frames</c> on the daemon's own <c>listen</c> address, or <c>meep://:7390/Frames</c> (any
    /// network) or <c>meep://127.0.0.1:7390/Frames</c> on a port of its own.
    /// </summary>
    [Positional]
    public required string Url { get; init; }

    /// <summary>
    /// The certificate for a port of its own: a PEM file, or a PKCS#12 file without a password. Without it, Listen makes
    /// one for itself, which is enough: both daemons sign its hash, so a machine in the middle can't show its own (Q451).
    /// </summary>
    [FilePath]
    public string? Certificate { get; init; }

    /// <summary>The certificate's private key, as a PEM file, when it isn't in the certificate's own file.</summary>
    [FilePath]
    public string? Key { get; init; }

    /// <summary>How many messages a sender may send past what this Listen has acknowledged (Q458). 256 unless set.</summary>
    public int Window
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Window), "The window must be at least 1 message.");
    } = 256;

    /// <summary>The longest frame taken, decompressed, in bytes: 16MB unless set. A longer one closes its connection.</summary>
    public long MaxSize
    {
        get;
        init => field = value is > 0 and <= int.MaxValue / 2 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSize), "max-size= must be at least 1 byte, and less than 1GB.");
    } = PeerUnpacker.DefaultMaxFrameBytes;

    /// <summary>
    /// How many of the messages it has taken it remembers the IDs of, to drop one sent again (Q456): 16,384 unless set.
    /// Messages sent again after a reconnect are dropped whatever it's set to.
    /// </summary>
    public int Remember
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Remember), "remember= must be at least 1 message.");
    } = 16_384;

    /// <summary>
    /// Whether the modules below never drop what it emits (Q468): each waits for room in the one below it, so a slow one
    /// slows the sender rather than losing messages. Off unless set: a module that other sources feed too, such as a
    /// timer, would hold everything they send while it waits, without limit.
    /// </summary>
    public bool Lossless { get; init; }

    /// <summary>How often to ping each sender, closing connections that stop answering. 30 seconds unless set; 0 turns it off.</summary>
    public TimeSpan Ping
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Ping), "The ping can't be less than zero.");
    } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// One connection to a meep:// inbox: the handshake both ways, then each frame of messages, emitted in order once each,
/// and acknowledged.
/// </summary>
/// <param name="socket">The connection, just opened.</param>
/// <param name="inbox">The inbox's name.</param>
/// <param name="binding">What each daemon's answer is bound to: the hash of the certificate presented.</param>
/// <param name="remote">The other end's address and port, for notices.</param>
/// <param name="client">The other end's address, to count it by until it says which Send it is.</param>
/// <param name="parameters">The Listen's parameters.</param>
/// <param name="sessions">The sessions the Listen follows.</param>
/// <param name="context">The Listen's context.</param>
internal sealed class MeepInboxConnection(WebSocket socket, string inbox, string? binding, string remote, string client, MeepListenParameters parameters, MeepSessions sessions, ModuleContext context)
{
    // Where its messages are counted as coming from: the Send at the other end, once it has said (Peers.Origin).
    private string _from = client;
    private Tally? _tally;

    // Made when there's something to count, so a client that says its origin isn't listed by its address too.
    private Tally Tally => _tally ??= context.Arrival(_from);

    public async Task ServeAsync(CancellationToken cancellationToken)
    {
        string why;
        try
        {
            why = await RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MeepWire.CloseAsync(socket, WebSocketCloseStatus.EndpointUnavailable, "The daemon is stopping.").ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            return; // the other end went away
        }
        catch (RecordingFormatException exception)
        {
            why = exception.Message;
            Tally.Count(rejected: 1);
            context.Notice($"closed a connection from {remote} to inbox {inbox}: {why}", quotesMessages: false);
            await MeepWire.CloseAsync(socket, WebSocketCloseStatus.InvalidPayloadData, why).ConfigureAwait(false);
            return;
        }
        await MeepWire.CloseAsync(socket, WebSocketCloseStatus.NormalClosure, why).ConfigureAwait(false);
    }

    // The connection, until it ends; says why it did. A refusal closes it here, with the reason.
    private async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        var trust = context.PeerTrust;
        var nonce = trust.Challenge();
        await MeepWire.SendLineAsync(socket, ConnectionChallenge.ChallengeLine(nonce), cancellationToken).ConfigureAwait(false);
        var answer = await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false);
        // The sender sends its hello straight after its answer, so this is when the hello's clock was read, give or
        // take the same trip. The hello itself is read only after the answer is checked, which takes over a second on
        // a small machine that has just started.
        var answered = context.Time.GetTimestamp();
        var answeredAt = MeepWire.Now(context.Time);
        if (answer is null)
        {
            trust.ForgetChallenge(nonce);
            return "The challenge wasn't answered.";
        }
        var proof = Proving.Prove(context, nonce, answer, binding, tls: null, out var unread);
        if (proof is null)
            return await RefuseAsync($"its answer to the challenge can't be read: {unread}").ConfigureAwait(false);
        var sender = trust.Check(proof, PeerEnd.Sender, inbox);
        if (sender.Refusal is { } refusal)
            return await RefuseAsync(refusal).ConfigureAwait(false);

        if (await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false) is not { } helloLine || MeepHello.Read(helloLine) is not { } hello)
            return await RefuseAsync("its second line wasn't a MEEP-HELLO with a session and a challenge").ConfigureAwait(false);
        if (hello.Origin is { } origin)
            _from = Peers.MeepScheme + origin;
        string ours;
        try
        {
            ours = await trust.AnswerAsync(hello.Nonce, proof.Address, binding, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            context.Notice($"couldn't prove who this daemon is to {sender.Who}: {exception.Message}", quotesMessages: false);
            return await RefuseAsync($"this daemon can't prove who it is: {exception.Message}").ConfigureAwait(false);
        }
        var held = (long)context.Time.GetElapsedTime(answered).TotalMilliseconds;
        await MeepWire.SendLineAsync(socket, ours, cancellationToken).ConfigureAwait(false);

        using var session = await sessions.JoinAsync(hello.Session, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return await RefuseAsync($"this inbox is following {MeepSessions.Limit} senders already").ConfigureAwait(false);
        var clock = context.Time;
        var offset = TimeSpan.FromMilliseconds(hello.Clock - answeredAt);
        if (hello.Clock != 0 && offset.Duration() > TimeSpan.FromSeconds(1))
            context.Notice($"{sender.Who}'s clock is {Describe(offset)} this one's. Deadlines don't depend on it, but its messages' times will look {(offset > TimeSpan.Zero ? "late" : "early")}.", quotesMessages: false);
        var welcome = new MeepWelcome(session.Through, parameters.Window, [.. context.FamNames.Order(StringComparer.Ordinal)], MeepWire.Now(clock), context.HostId, held);
        await MeepWire.SendLineAsync(socket, welcome.ToLine(), cancellationToken).ConfigureAwait(false);

        var build = new BuildOptions
        {
            Clock = clock,
            ToEmit = true,
            Vouched = sender.Vouches,
            Origin = hello.Origin is { } told ? Peers.PipelineIn(told) : new ModuleOrigin(OriginKind.Meep, hello.Daemon, null),
        };
        var limits = CodecLimits.Default with { MaxSegmentBytes = (int)parameters.MaxSize, MaxBlockBytes = (int)parameters.MaxSize };
        using var packer = new PeerPacker();
        using var unpacker = new PeerUnpacker((int)parameters.MaxSize);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Replaced);
        await foreach (var frame in MeepWire.ReceiveFramesAsync(socket, unpacker, (int)parameters.MaxSize, ending.Token).ConfigureAwait(false))
        {
            switch (frame)
            {
                case MessagesFrame { Channel: 0 } messages:
                    proof = context.UnderPipeline(proof);
                    await TakeAsync(messages, session, build with { Root = proof }, limits, ending.Token).ConfigureAwait(false);
                    await MeepWire.SendFramesAsync(socket, packer, [new AckFrame(0, session.Through, parameters.Window)], ending.Token).ConfigureAwait(false);
                    break;
                case CloseFrame close:
                    return close.Why;
                default:
                    throw new RecordingFormatException($"A {frame.GetType().Name} came to an inbox, which takes only messages on channel 0 for now.");
            }
        }
        return "Goodbye.";
    }

    // Emits each message in a frame it hasn't taken before, once there's room for it, in order.
    private async Task TakeAsync(MessagesFrame frame, MeepSession.Held session, BuildOptions build, CodecLimits limits, CancellationToken cancellationToken)
    {
        var read = PeerMessages.Read(frame.Segment, limits, build);
        context.CountBytes(received: frame.Segment.Length, sent: 0);
        Tally.Count(received: read.Messages.Count, bytesReceived: frame.Segment.Length);
        // What it's about still arrives, as a stub, as from a recording.
        foreach (var problem in read.Problems)
            context.Notice($"couldn't read all of what arrived at inbox {inbox}: {problem}");
        var expired = 0;
        var again = 0;
        var sent = frame.Sent ?? context.Time.GetUtcNow().UtcDateTime; // with no clock of the sender's, deadlines are read on this one's
        for (var i = 0; i < read.Messages.Count; i++)
        {
            var sequence = frame.First + i;
            if (sequence <= session.Through)
                continue; // sent again after a reconnect, and taken already
            var id = read.Messages[i].Message.Id;
            if (!sessions.Seen.Add(id))
            {
                again++;
            }
            else if (read.Messages[i].Arrived(context.Time, sent) is { } message)
            {
                try
                {
                    await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    sessions.Seen.Forget(id); // not taken, so it can come again
                    throw;
                }
                context.Emit(message);
            }
            else
            {
                expired++;
            }
            session.Through = sequence;
        }
        if (expired > 0)
            context.Notice($"dropped {expired} message{(expired == 1 ? "" : "s")} that arrived at inbox {inbox} with no time left", quotesMessages: false);
        if (again > 0)
            context.Notice($"dropped {again} message{(again == 1 ? "" : "s")} that arrived at inbox {inbox} again, having been taken already", quotesMessages: false);
    }

    private async Task<string> RefuseAsync(string why)
    {
        Tally.Count(rejected: 1);
        context.Notice($"refused a connection from {remote} to inbox {inbox}: {why}", quotesMessages: false);
        await MeepWire.CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, why).ConfigureAwait(false);
        return why;
    }

    private static string Describe(TimeSpan offset) =>
        $"{offset.Duration().TotalSeconds:0.#} seconds {(offset > TimeSpan.Zero ? "ahead of" : "behind")}";
}

/// <summary>
/// The sending sessions an inbox follows: for each, the highest sequence number it has taken, kept for 10 minutes after
/// its last connection ends, so messages sent again after a reconnect are dropped. A new connection for a session ends
/// the one before it. Also the IDs of the last messages it took from any of them, so one that comes again by another
/// way is dropped too (Q456).
/// </summary>
/// <param name="remember">How many message IDs to remember.</param>
internal sealed class MeepSessions(int remember)
{
    /// <summary>The most sessions followed at once.</summary>
    public const int Limit = 10_000;

    /// <summary>How long a session is remembered after its last connection ends.</summary>
    public static readonly TimeSpan Forget = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<Guid, MeepSession> _sessions = new();

    /// <summary>The IDs of the messages taken lately.</summary>
    public MeepSeen Seen { get; } = new(remember);

    /// <summary>The session, held for this connection alone, or null if too many are followed already.</summary>
    public async Task<MeepSession.Held?> JoinAsync(Guid id, CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        if (!_sessions.ContainsKey(id) && _sessions.Count >= Limit)
        {
            foreach (var (key, old) in _sessions)
            {
                if (old.IdleSince is { } since && now - since > Forget.TotalMilliseconds)
                    _sessions.TryRemove(key, out _);
            }
            if (_sessions.Count >= Limit)
                return null;
        }
        var session = _sessions.GetOrAdd(id, _ => new MeepSession());
        return await session.HoldAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The IDs of the last messages an inbox took, so it can drop one that comes again (Q456): a set, and the order they came
/// in, so the oldest is forgotten when it's full.
/// </summary>
/// <param name="capacity">How many it remembers.</param>
internal sealed class MeepSeen(int capacity)
{
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _ids = new(Math.Min(capacity, 1024));
    private readonly Guid[] _order = new Guid[capacity];
    private int _next;

    /// <summary>Remembers <paramref name="id"/>, and says whether it's new; false if it was taken already.</summary>
    public bool Add(Guid id)
    {
        lock (_lock)
        {
            if (!_ids.Add(id))
                return false;
            ref var slot = ref _order[_next];
            if (_ids.Count > _order.Length)
                _ids.Remove(slot); // the oldest
            slot = id;
            _next = (_next + 1) % _order.Length;
            return true;
        }
    }

    /// <summary>Forgets <paramref name="id"/>, for a message that wasn't taken after all.</summary>
    public void Forget(Guid id)
    {
        lock (_lock)
            _ids.Remove(id);
    }
}

/// <summary>One sending session's place, held by one connection at a time.</summary>
internal sealed class MeepSession
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private CancellationTokenSource _replaced = new();

    /// <summary>The highest sequence number taken.</summary>
    public long Through { get; set; }

    /// <summary>When its last connection ended, as <see cref="Environment.TickCount64"/>, or null while one holds it.</summary>
    public long? IdleSince { get; private set; } = Environment.TickCount64;

    /// <summary>Ends the connection holding it, if any, and holds it for the next.</summary>
    public async Task<Held> HoldAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource previous;
        lock (_one)
        {
            previous = _replaced;
            _replaced = new CancellationTokenSource();
        }
        await previous.CancelAsync().ConfigureAwait(false);
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        previous.Dispose();
        IdleSince = null;
        CancellationToken replaced;
        lock (_one)
            replaced = _replaced.Token;
        return new Held(this, replaced);
    }

    /// <summary>The session, held by one connection until it's disposed.</summary>
    public sealed class Held(MeepSession session, CancellationToken replaced) : IDisposable
    {
        /// <summary>Cancelled when another connection for the session takes it.</summary>
        public CancellationToken Replaced => replaced;

        public long Through
        {
            get => session.Through;
            set => session.Through = value;
        }

        public void Dispose()
        {
            session.IdleSince = Environment.TickCount64;
            session._one.Release();
        }
    }
}

/// <summary>
/// The inboxes a daemon takes on its own <c>listen</c> address (Q449): each <c>Listen "meep:///Inbox"</c> adds one, and
/// the daemon hands it each WebSocket to <c>/meep/Inbox</c>. Found by the daemon's ID, so a process with two daemons, as
/// tests have, keeps them apart.
/// </summary>
public sealed class MeepInboxes
{
    private static readonly ConcurrentDictionary<string, MeepInboxes> s_hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<HttpContext, string?, Task>> _inboxes = new(StringComparer.Ordinal);

    private MeepInboxes(string where) => Where = where;

    /// <summary>The host and port the daemon listens on, as a Listen reports where it is.</summary>
    public string Where { get; }

    /// <summary>The inboxes of the daemon whose ID is <paramref name="hostId"/>, if it takes any.</summary>
    public static MeepInboxes? Of(string? hostId) => hostId is null ? null : s_hosts.GetValueOrDefault(hostId);

    /// <summary>Starts taking inboxes for a daemon, listening at <paramref name="where"/>; dispose the result when it stops.</summary>
    public static IDisposable Host(string hostId, string where)
    {
        ArgumentNullException.ThrowIfNull(hostId);
        var inboxes = new MeepInboxes(where);
        s_hosts[hostId] = inboxes;
        return new Unhosting(hostId, inboxes);
    }

    /// <summary>
    /// Hands a WebSocket to <c>/meep/Inbox</c> to its Listen, with the binding of the daemon's certificate; or answers
    /// 404 if no Listen takes that inbox.
    /// </summary>
    public Task AcceptAsync(HttpContext http, string? binding)
    {
        ArgumentNullException.ThrowIfNull(http);
        var path = http.Request.Path.Value ?? "";
        var inbox = path.StartsWith(MeepAddress.PathPrefix, StringComparison.Ordinal) ? Uri.UnescapeDataString(path[MeepAddress.PathPrefix.Length..]) : "";
        if (_inboxes.TryGetValue(inbox, out var accept))
            return accept(http, binding);
        http.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Adds an inbox; dispose the result to take it away. A pipeline's Listen adds its own; the daemon adds those whose
    /// names start with @, such as @raft, which no Listen may take (<see cref="MeepAddress.WhyNotInbox"/>).
    /// </summary>
    /// <param name="inbox">The inbox's name.</param>
    /// <param name="accept">Takes each connection to it, with the hash of the certificate the daemon's address shows.</param>
    /// <exception cref="InvalidOperationException">Another Listen takes it already.</exception>
    public IAsyncDisposable Add(string inbox, Func<HttpContext, string?, Task> accept)
    {
        if (!_inboxes.TryAdd(inbox, accept))
            throw new InvalidOperationException($"Another Listen on this daemon takes the inbox {inbox} already.");
        return new Removal(this, inbox, accept);
    }

    private sealed class Removal(MeepInboxes inboxes, string inbox, Func<HttpContext, string?, Task> accept) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            inboxes._inboxes.TryRemove(new KeyValuePair<string, Func<HttpContext, string?, Task>>(inbox, accept));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Unhosting(string hostId, MeepInboxes inboxes) : IDisposable
    {
        public void Dispose() => s_hosts.TryRemove(new KeyValuePair<string, MeepInboxes>(hostId, inboxes));
    }
}

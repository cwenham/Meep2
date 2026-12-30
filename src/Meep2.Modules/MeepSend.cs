using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using Meep2.Codec;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Send's meep:// inflection: sends each message, with as much of its family as the other daemon's pipeline reads, to
/// an inbox on another daemon, where its Listen emits it as the same message (meep-transport.md). In Meeplang:
/// <c>Send "meep://blackberry.local/Frames"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Messages carry on downstream at once; Send doesn't wait for the other daemon. Each address has a connection of its
/// own from this Send, a WebSocket over TLS, opened with the first message. This daemon answers the other's challenge
/// with its peer identity (<c>meep trust peer</c>), or <c>credential=</c> and <c>identity=</c>, and the other daemon must
/// answer this one's with a credential this machine trusts that holds <c>meep.peer.receive</c> for the address's host
/// (Q453). Nothing is sent before both have.
/// </para>
/// <para>
/// Send holds each message until the other daemon acknowledges it, and sends what it holds again after a reconnect, so
/// each arrives at least once while both daemons run, and the other daemon drops one whose ID it has taken already
/// (Q456). It sends them in order, though that isn't promised (Q460). It holds at most <c>window=</c> messages, 256
/// unless set; when that's full, Send waits, and its own input fills (Q458). While the other daemon can't be reached, it
/// tries again after a random wait of up to 1 second, then up to 2, 4 and so on to 30, for as long as the pipeline runs;
/// a message that expires meanwhile is dropped and counted (Q459). When the pipeline finishes, Send waits up to <c>drain=</c> (10 seconds unless set) for
/// what it holds to be acknowledged.
/// </para>
/// <para>
/// A message's ancestors travel as stubs, except those the other daemon's pipeline reads with <c>fam.X</c>, which it
/// says as the connection opens, or as <c>family=</c> says (Q455). Credentials, verifications and proofs travel whole.
/// Text and bytes longer than <c>bodies=</c> are cut there, and secret headers left out, as <c>Record</c> does. Its
/// deadline travels as the time it has left, or as <c>deadlines=</c> says (Q462). Errors are left alone, so they carry on to whatever handles them.
/// </para>
/// </remarks>
[Verb("Send", Inflection = "Meep")]
[ChecksPermission(MeepPermissions.NetworkSend, "the host and port it sends to")]
[ChecksPermission(MeepPermissions.FilesRead, "its credential and identity, if it's given them")]
[Role(VerbRole.Outlet)]
[Emits(typeof(MeepConnected), When = nameof(MeepSendParameters.Connections))]
[Emits(typeof(MeepDisconnected), When = nameof(MeepSendParameters.Connections))]
public sealed class MeepSend(MeepSendParameters parameters) : APassthrough<Message>, IAsyncDisposable, ISendsTo, IChosenByParameters<MeepSendParameters>, IHasExit<MeepSendParameters>, IDryTarget
{
    /// <summary>The daemon at its address, always encrypted: the message itself goes there.</summary>
    public static Exit ExitWith(MeepSendParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return forErrors ? Exit.None : Exit.To(parameters.Url);
    }

    private readonly ConcurrentDictionary<string, MeepSender> _senders = new(StringComparer.Ordinal);

    // MeepConnected and MeepDisconnected, which its connections report as they open and close.
    private readonly MeepReports _reports = new();

    /// <summary>Takes meep:// addresses with a host.</summary>
    public static string? WhyNot(MeepSendParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if ((parameters.Credential is null) != (parameters.Identity is null))
            return "needs both credential= and identity= to prove who it is with, or neither, for this daemon's peer identity";
        var url = parameters.Url.Evaluate(message);
        if (!MeepAddress.TryParse(url, out var address, out var why))
            return why;
        return address.Host is null ? $"needs a host to send to, as in meep://blackberry.local/{address.Inbox}" : null;
    }

    /// <inheritdoc/>
    public Computed<string> Address => parameters.Url;

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage error)
        {
            context.LeftAlone(error);
            return;
        }
        MessageAddress written;
        try
        {
            written = MessageAddress.For(parameters.Url, message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        if (!TryAddress(written, out var address, out var why))
        {
            context.EmitError(why);
            return;
        }
        var reach = Demand(address, written, message, context);
        var sender = _senders.GetOrAdd($"{address.Signed} {reach}", _ => new MeepSender(address, reach, parameters, context, report =>
        {
            // Once the pipeline is stopping, there's no flush to come, and nothing to tell.
            if (context.Stopping.IsCancellationRequested)
                return;
            _reports.Add(report);
            context.FlushAfter(TimeSpan.Zero);
        }));
        // Kept until the other daemon takes it, so the pipeline stays open for it and flushes Send as it finishes.
        context.Keep(message);
        await sender.Outbox.AddAsync(message, cancellationToken).ConfigureAwait(false);
        sender.Start();
    }

    /// <summary>The address it would have sent to, checked as it would be, with its credential's files (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context)
    {
        var written = MessageAddress.For(parameters.Url, message);
        if (!TryAddress(written, out var address, out var why))
            return new DryAction(written.Text) { Refused = why };
        return DryAction.Demanding(address.ToString(), () => Demand(address, written, message, context));
    }

    // The meep:// address worked out for a message, if it can send there; if not, why, as an error says it.
    private static bool TryAddress(MessageAddress written, [NotNullWhen(true)] out MeepAddress? address, [NotNullWhen(false)] out string? why)
    {
        if (MeepAddress.TryParse(written.Text, out address, out why) && address.Host is not null)
            return true;
        why = $"Send.Meep {why ?? $"needs a host to send to, not {written.Text}"}";
        return false;
    }

    // Checks the message may send there, that it isn't too sensitive to go there, and that it may read the credential and
    // identity it proves who it is with, if it's given them; and says which addresses it may reach.
    private NetworkReach Demand(MeepAddress address, MessageAddress written, Message message, ModuleContext context)
    {
        var reach = context.DemandEndpoint(MeepPermissions.NetworkSend, message, address.Host!, address.PortOrDefault, writtenInFull: written.HostWrittenInFull);
        context.DemandClear(message, Exit.To(address.Host!, encrypted: true, written.HostWrittenInFull));
        if (parameters.Credential is { } credential && parameters.Identity is { } identity)
        {
            context.DemandFile(MeepPermissions.FilesRead, message, HomeFolder.Expand(credential), writtenInFull: true, carryMark: false);
            context.DemandFile(MeepPermissions.FilesRead, message, HomeFolder.Expand(identity), writtenInFull: true, carryMark: false);
        }
        return reach;
    }

    /// <summary>When the pipeline finishes, waits up to <c>drain=</c> for what's held to be acknowledged.</summary>
    protected override async ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        _reports.EmitAll(context);
        if (!context.Finishing || _senders.IsEmpty)
            return;
        // Asked to stop, it stops waiting: what it still holds is lost, as it would be if the daemon stopped.
        using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Stopping);
        within.CancelAfter(parameters.Drain);
        try
        {
            // What the connections report while it waits goes out as it comes, since no other flush can run meanwhile.
            var drained = Task.WhenAll(_senders.Values.Select(s => s.DrainedAsync(within.Token)));
            while (!drained.IsCompleted)
            {
                await Task.WhenAny(drained, _reports.Next).ConfigureAwait(false);
                _reports.EmitAll(context);
            }
            await drained.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var left = _senders.Values.Sum(s => s.Outbox.Count);
            context.Notice(context.Stopping.IsCancellationRequested
                ? $"stopped with {left} message{(left == 1 ? "" : "s")} not acknowledged, as the pipeline was asked to stop"
                : $"stopped with {left} message{(left == 1 ? "" : "s")} not acknowledged after waiting {DurationText.Write(parameters.Drain)}", quotesMessages: false);
        }
    }

    /// <summary>Closes its connections, letting go of what they hold.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var sender in _senders.Values)
            await sender.DisposeAsync().ConfigureAwait(false);
        _senders.Clear();
    }
}

/// <summary>
/// What a meep:// Send's connections report as they open and close, held until the module can emit them: a module emits
/// only while it handles a message or flushes, and connections come and go in between.
/// </summary>
internal sealed class MeepReports
{
    private readonly ConcurrentQueue<Message> _waiting = new();
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when something is next reported.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void Add(Message report)
    {
        _waiting.Enqueue(report);
        Interlocked.Exchange(ref _next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>Emits everything reported so far; call it while flushing.</summary>
    public void EmitAll(ModuleContext context)
    {
        while (_waiting.TryDequeue(out var report))
            context.EmitLater(report);
    }
}

/// <summary>Parameters for <see cref="MeepSend"/>.</summary>
public sealed record MeepSendParameters
{
    /// <summary>The inbox to send to, worked out for each message: <c>meep://host/Inbox</c>, or <c>meep://host:port/Inbox</c>.</summary>
    [Positional]
    public required Computed<string> Url { get; init; }

    /// <summary>
    /// A credential to prove who this daemon is with, instead of its peer identity: its file, read once the message holds
    /// <c>meep.files.read</c> for it. Needs <see cref="Identity"/>.
    /// </summary>
    [FilePath]
    public string? Credential { get; init; }

    /// <summary>The credential's private key.</summary>
    [FilePath]
    public string? Identity { get; init; }

    /// <summary>How many messages Send holds that the other daemon hasn't acknowledged, beyond which it waits (Q458). 256 unless set.</summary>
    public int Window
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Window), "The window must be at least 1 message.");
    } = 256;

    /// <summary>
    /// How much of each message's family travels with content: <c>named</c>, the ancestors the other daemon's pipeline
    /// reads with <c>fam.X</c> (the default); <c>full</c>, all of them; or <c>stubs</c>, none (Q455).
    /// </summary>
    public FamilyRule Family { get; init; } = FamilyRule.Named;

    /// <summary>The longest text or bytes sent whole, in bytes; a longer one is cut there, as Record cuts it. 1MB unless set.</summary>
    public long Bodies
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Bodies), "Bodies must be at least 1 byte.");
    } = 1024 * 1024;

    /// <summary>How long Send waits, when the pipeline finishes, for what it holds to be acknowledged. 10 seconds unless set.</summary>
    public TimeSpan Drain
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Drain), "drain= can't be less than zero.");
    } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How deadlines cross to the other daemon: <c>left</c>, as the time each had left, which clocks that disagree don't
    /// change (the default); <c>trip</c>, as that less half the round trip; or <c>utc</c>, as the time each expires, for
    /// daemons whose clocks agree (Q462).
    /// </summary>
    public DeadlineRule Deadlines { get; init; } = DeadlineRule.Left;

    /// <summary>Also emits <see cref="MeepConnected"/> as each connection opens and <see cref="MeepDisconnected"/> as it ends.</summary>
    public bool Connections { get; init; }

    /// <summary>How often to ping the other daemon, closing the connection if it stops answering. 30 seconds unless set; 0 turns it off.</summary>
    public TimeSpan Ping
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Ping), "The ping can't be less than zero.");
    } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// One meep:// Send's connection to one inbox: opening it and proving both ways, sending what its <see cref="Outbox"/>
/// holds as the receiver's window allows, taking acknowledgements, and opening it again when it drops.
/// </summary>
/// <param name="address">The inbox.</param>
/// <param name="reach">The addresses it may connect to, as the Send's permission allows.</param>
/// <param name="parameters">The Send's parameters.</param>
/// <param name="context">The Send's context, for notices, the clock and the trust store.</param>
/// <param name="report">Takes <see cref="MeepConnected"/> and <see cref="MeepDisconnected"/> for the module to emit, with <c>connections=true</c>.</param>
internal sealed class MeepSender(MeepAddress address, NetworkReach reach, MeepSendParameters parameters, ModuleContext context, Action<Message> report) : IAsyncDisposable
{
    /// <summary>The most messages in one frame.</summary>
    public const int MostInFrame = 64;

    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _starting = new();
    private readonly string _endpoint = Peers.Endpoint(address.Host!, address.PortOrDefault);
    private Tally? _tally;
    private Task? _running;
    private string? _lastProblem;

    /// <summary>What it has to send, and has sent without its being acknowledged.</summary>
    public MeepOutbox Outbox { get; } = new(parameters.Window, context.LetGo);

    // The counts for the daemon it sends to: what crosses each connection, so a message sent again counts again, as its bytes do.
    private Tally Tally => _tally ??= context.Destination(_endpoint);

    /// <summary>Starts connecting, if it hasn't.</summary>
    public void Start()
    {
        lock (_starting)
            _running ??= Task.Run(() => RunAsync(_stopping.Token));
    }

    /// <summary>Completes once everything it holds has been acknowledged.</summary>
    public async Task DrainedAsync(CancellationToken cancellationToken)
    {
        while (Outbox.Count > 0)
            await Outbox.Changed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Connects, sends, and connects again, until it's stopped.
    private async Task RunAsync(CancellationToken stopping)
    {
        var backoff = new MeepBackoff();
        while (!stopping.IsCancellationRequested)
        {
            string why;
            var opened = false;
            var refused = false;
            try
            {
                why = await ConnectionAsync(() =>
                {
                    opened = true;
                    backoff.Reset();
                }, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (Reaching.Refusal(exception) is { } denied)
            {
                why = denied.Message;
            }
            catch (Exception exception)
            {
                // Whatever went wrong, the connection is gone; say why and try again, rather than stop sending.
                refused = exception is RefusedException;
                why = exception.InnerException is { } inner && exception is WebSocketException or HttpRequestException ? $"{exception.Message} {inner.Message}" : exception.Message;
            }
            // One that opened and then dropped isn't a failure: what it hadn't delivered is sent again on the next.
            if (!opened)
                Tally.Count(failed: refused ? 0 : 1, rejected: refused ? 1 : 0);
            if (parameters.Connections)
                report(new MeepDisconnected { Url = address.ToString(), Reason = why, Waiting = Outbox.Count });
            if (why != _lastProblem)
            {
                context.Notice($"not connected to {address}: {why} Trying again, as long as the pipeline runs.", quotesMessages: !parameters.Url.IsConstant);
                _lastProblem = why;
            }
            try
            {
                await Task.Delay(backoff.Next(), stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // One connection, from opening to its end; says why it ended.
    private async Task<string> ConnectionAsync(Action connected, CancellationToken stopping)
    {
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(MeepWire.Subprotocol);
        socket.Options.KeepAliveInterval = parameters.Ping;
        if (parameters.Ping > TimeSpan.Zero)
            socket.Options.KeepAliveTimeout = parameters.Ping;
        // Any certificate will do: both daemons sign its hash, so one shown by a machine in the middle fails (Q451).
        X509Certificate2? server = null;
        var handler = Reaching.Handler(reach);
        handler.UseProxy = false; // daemon to daemon, and the reach is checked against the address connected to
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            server = certificate is null ? null : new X509Certificate2(certificate);
            return certificate is not null;
        };
        using var invoker = new HttpMessageInvoker(handler);
        using (var opening = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            opening.CancelAfter(MeepWire.HandshakeWithin);
            await WebSocketHandshake.ConnectAsync(socket, address.WebSocket, invoker, opening.Token).ConfigureAwait(false);
        }
        using (server)
        {
            var binding = ConnectionChallenge.BindingOf(server);
            var trust = context.PeerTrust;

            // Answers the receiver's challenge, then challenges it.
            var challenge = await MeepWire.ReceiveLineAsync(socket, stopping).ConfigureAwait(false) ?? throw Ended(socket, "before its challenge");
            if (!ConnectionChallenge.TryReadChallenge(challenge, out var theirs))
                throw new IOException("Its first message wasn't a challenge: it may not be a meep:// inbox.");
            await MeepWire.SendLineAsync(socket, await AnswerAsync(theirs, server, binding, trust, stopping).ConfigureAwait(false), stopping).ConfigureAwait(false);
            var ours = trust.Challenge();
            var asked = context.Time.GetTimestamp();
            // It hasn't proved who it is yet, so it's told which pipeline this is only where HTTP would say so (S11).
            var origin = MeepHosts.MayTell(_endpoint, address.Host!) ? context.Origin : null;
            await MeepWire.SendLineAsync(socket, new MeepHello(Outbox.Session, ours, MeepWire.Now(context.Time), context.HostId, origin).ToLine(), stopping).ConfigureAwait(false);
            var answer = await MeepWire.ReceiveLineAsync(socket, stopping).ConfigureAwait(false);
            var asking = context.Time.GetElapsedTime(asked); // with the time it took to check ours and sign its own
            if (answer is null)
            {
                trust.ForgetChallenge(ours);
                throw Ended(socket, "instead of answering this daemon's credential");
            }
            if (!ConnectionChallenge.TryReadAnswer(answer, out var signedFor, out _, out _) || signedFor != address.Signed)
                throw new InvalidOperationException($"It answered this daemon's challenge for {signedFor}, not {address.Signed}.");
            var receiver = trust.CheckAnswer(ours, answer, binding, PeerEnd.Receiver, address.Host!);
            if (receiver.Refusal is { } refusal)
            {
                await MeepWire.CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Not trusted here.").ConfigureAwait(false);
                throw new InvalidOperationException($"It isn't trusted to receive: {refusal}");
            }
            if (await MeepWire.ReceiveLineAsync(socket, stopping).ConfigureAwait(false) is not { } welcomeLine || MeepWelcome.Read(welcomeLine) is not { } welcome)
                throw Ended(socket, "instead of welcoming this daemon");

            connected();
            Tally.Meep(welcome.Daemon);
            _lastProblem = null;
            Outbox.Acknowledge(welcome.Through);
            Outbox.Rewind();
            var trip = asking - TimeSpan.FromMilliseconds(Math.Min(welcome.Held, (long)asking.TotalMilliseconds));
            var offset = TimeSpan.FromMilliseconds(welcome.Clock - MeepWire.Now(context.Time));
            if (parameters.Connections)
                report(new MeepConnected { Url = address.ToString(), Peer = receiver.Who, ClockOffset = offset });
            return await ExchangeAsync(socket, welcome, origin is null ? OriginRule.Hidden : OriginRule.All, trip, stopping).ConfigureAwait(false);
        }
    }

    // This daemon's answer to the receiver's challenge: with credential= and identity=, or its peer identity.
    private async Task<string> AnswerAsync(string nonce, X509Certificate2? server, string? binding, PeerTrust trust, CancellationToken cancellationToken)
    {
        if (parameters.Credential is { } credential && parameters.Identity is { } identity)
        {
            using var prover = ConnectionProver.Load(credential, identity);
            return await prover.AnswerAsync(ConnectionChallenge.ChallengeLine(nonce), address.Signed, server, cancellationToken).ConfigureAwait(false);
        }
        return await trust.AnswerAsync(nonce, address.Signed, binding, cancellationToken).ConfigureAwait(false);
    }

    // Sends what the outbox holds as the window allows, and takes acknowledgements, until the connection ends.
    // origins is what it may be told of where messages were made; trip is the round trip measured as it opened.
    private async Task<string> ExchangeAsync(WebSocket socket, MeepWelcome welcome, OriginRule origins, TimeSpan trip, CancellationToken stopping)
    {
        var window = (long)welcome.Window;
        var options = new WriteOptions { Family = parameters.Family, FamNames = welcome.Fam.ToHashSet(StringComparer.Ordinal), Bodies = parameters.Bodies, Origins = origins, Clock = context.Time };
        using var packer = new PeerPacker();
        using var unpacker = new PeerUnpacker();
        string? closedWith = null;
        var reading = Task.Run(async () =>
        {
            await foreach (var frame in MeepWire.ReceiveFramesAsync(socket, unpacker, PeerUnpacker.DefaultMaxFrameBytes, stopping).ConfigureAwait(false))
            {
                switch (frame)
                {
                    case AckFrame { Channel: 0 } ack:
                        Interlocked.Exchange(ref window, ack.Window);
                        Outbox.Acknowledge(ack.Through);
                        break;
                    case CloseFrame close:
                        closedWith = close.Why;
                        return;
                    default:
                        throw new RecordingFormatException($"A {frame.GetType().Name} came back from an inbox, which sends only acknowledgements on channel 0.");
                }
            }
        }, stopping);
        while (true)
        {
            var changed = Outbox.Changed;
            var through = Outbox.Acknowledged + Interlocked.Read(ref window);
            // As Nagle's algorithm does: a frame goes at once when nothing sent is waiting for its acknowledgement, and
            // otherwise once it's full, or the acknowledgement comes; so a busy Send sends full frames, and one message
            // alone isn't held up.
            long first = 0;
            var ready = Outbox.ReadyToSend(through);
            IReadOnlyList<Message> batch = ready >= MostInFrame || ready > 0 && !Outbox.InFlight ? Outbox.Take(MostInFrame, through, out first) : [];
            if (batch.Count > 0)
            {
                var segment = PeerMessages.Write(batch, options);
                await MeepWire.SendFramesAsync(socket, packer, [new MessagesFrame(0, first, Sent(trip), segment)], stopping).ConfigureAwait(false);
                context.CountBytes(received: 0, sent: segment.Length);
                Tally.Count(sent: batch.Count, bytesSent: segment.Length);
                continue;
            }
            if (await Task.WhenAny(changed, reading).ConfigureAwait(false) == reading)
            {
                await reading.ConfigureAwait(false); // its exception, if it ended with one
                if (socket.CloseStatus == WebSocketCloseStatus.InvalidPayloadData)
                    Tally.Count(rejected: 1); // a frame it couldn't read, or too long for it
                return closedWith ?? Closed(socket, "");
            }
        }
    }

    // The clock a frame gives, so the other daemon works out its messages' deadlines as deadlines= asks (Q462).
    private DateTime? Sent(TimeSpan trip)
    {
        var now = context.Time.GetUtcNow().UtcDateTime;
        return parameters.Deadlines switch
        {
            DeadlineRule.Utc => null,
            DeadlineRule.Trip => now + trip / 2,
            _ => now,
        };
    }

    // The handshake ended by the other daemon closing the socket: refused, if it says that's its policy.
    private static IOException Ended(WebSocket socket, string when) =>
        socket.CloseStatus == WebSocketCloseStatus.PolicyViolation ? new RefusedException(Closed(socket, when)) : new IOException(Closed(socket, when));

    // Why a socket closed, from its close status, for a message.
    private static string Closed(WebSocket socket, string when) =>
        socket.CloseStatusDescription is { Length: > 0 } reason
            ? $"It closed the connection{(when.Length > 0 ? " " + when : "")}: {reason}"
            : $"It closed the connection{(when.Length > 0 ? " " + when : "")}.";

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_running is { } running)
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }
        _stopping.Dispose();
    }

    // The other daemon wouldn't take the connection, as when it doesn't trust this one's credential.
    private sealed class RefusedException(string message) : IOException(message);
}

/// <summary>How a meep:// Send's deadlines cross to the other daemon (Q462).</summary>
public enum DeadlineRule
{
    /// <summary>As the time each message had left as it was sent, starting again on the other daemon's clock, so clocks that disagree don't change it.</summary>
    Left,

    /// <summary>As the time left, less half the round trip measured as the connection opened.</summary>
    Trip,

    /// <summary>As the time each expires, read on the other daemon's clock: for daemons whose clocks agree.</summary>
    Utc,
}

/// <summary>
/// How long a meep:// Send waits before it tries again (Q459): a random time up to a limit that doubles from 1 second to
/// 30 with each try, so senders that lost the same daemon don't all come back to it at once ("full jitter").
/// </summary>
internal sealed class MeepBackoff
{
    /// <summary>The limit on the first wait.</summary>
    public static readonly TimeSpan First = TimeSpan.FromSeconds(1);

    /// <summary>The limit the waits grow to.</summary>
    public static readonly TimeSpan Last = TimeSpan.FromSeconds(30);

    private TimeSpan _limit = First;

    /// <summary>Starts again from the first limit, as a connection opens.</summary>
    public void Reset() => _limit = First;

    /// <summary>The next wait, and doubles the limit for the one after.</summary>
    public TimeSpan Next()
    {
        var wait = _limit * Random.Shared.NextDouble();
        _limit = _limit * 2 > Last ? Last : _limit * 2;
        return wait;
    }
}

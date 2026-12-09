using System.Collections.Concurrent;
using System.Threading.Channels;
using Meep2.Codec;
using Meep2.Modules;
using Meep2.Raft;
using Meep2.SDK.Modules;
using Microsoft.AspNetCore.Http;

namespace Meep2.Daemon.Raft;

/// <summary>
/// The connections to the other members' <c>@raft</c> inboxes, one each, made again when they drop (raft.md, "Carried
/// over meep://", Q515). Frames are sent in order on each, with no acknowledgement: a frame that can't be sent, or that
/// finds a full queue, is dropped, as Raft expects of a network.
/// </summary>
/// <param name="selfId">This daemon's ID.</param>
/// <param name="trust">What proves who this daemon is, and checks the others.</param>
/// <param name="clock">The daemon's clock.</param>
/// <param name="log">Says when a connection to a member can't be made, or is made again.</param>
internal sealed class RaftPeers(string selfId, PeerTrust trust, TimeProvider clock, Action<string> log) : IAsyncDisposable
{
    /// <summary>The longest message either way: a snapshot's piece is 256 KiB, and a batch of entries 1 MiB.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    private const int Queue = 256;

    private readonly string _selfId = selfId;
    private readonly PeerTrust _trust = trust;
    private readonly TimeProvider _clock = clock;
    private readonly Action<string> _log = log;
    private readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The address a member is connected to now, and the last problem connecting.</summary>
    public (bool Connected, string? Problem)? StateOf(string id) =>
        _peers.TryGetValue(id, out var peer) ? (peer.Connected, peer.Problem) : null;

    /// <summary>
    /// Connects to each member of <paramref name="configuration"/> but this daemon, and lets go of those no longer in it
    /// unless they're in <paramref name="departing"/>: members a leader still sends to, so they learn they were removed.
    /// </summary>
    public void Update(Configuration configuration, IEnumerable<string>? departing = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var member in configuration.Members)
        {
            if (member.Id == _selfId || string.IsNullOrEmpty(member.Address))
                continue;
            var peer = _peers.GetOrAdd(member.Id, id => new Peer(this, id));
            peer.Address = member.Address;
        }
        // A daemon not yet in its own configuration, as one just invited is, keeps the members it was told of by
        // their frames (Reach) until its configuration names them.
        if (!configuration.Contains(_selfId))
            return;
        var keep = departing?.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var (id, peer) in _peers)
        {
            if (configuration.Find(id) is null && !keep.Contains(id) && _peers.TryRemove(id, out _))
                peer.Stop();
        }
    }

    /// <summary>
    /// Connects to a daemon the configuration doesn't name yet: the leader of a group this daemon has just been
    /// invited to, at the address its frames gave.
    /// </summary>
    public void Reach(string id, string address)
    {
        var peer = _peers.GetOrAdd(id, name => new Peer(this, name));
        peer.Address = address;
    }

    /// <summary>
    /// Queues a frame for a member, made by <paramref name="frame"/> on the member's own connection; false if it was
    /// dropped.
    /// </summary>
    public bool Send(string id, Func<PeerFrame> frame) => _peers.TryGetValue(id, out var peer) && peer.Queue.Writer.TryWrite(frame);

    /// <summary>Stops every connection.</summary>
    public void Clear()
    {
        foreach (var (id, peer) in _peers)
        {
            if (_peers.TryRemove(id, out _))
                peer.Stop();
        }
    }

    /// <summary>The address to reach a member's <c>@raft</c> at.</summary>
    /// <exception cref="FormatException">It isn't one.</exception>
    public static MeepAddress AddressOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var written = text.Contains("://", StringComparison.Ordinal) ? text : $"{MeepAddress.Scheme}://{text}";
        if (!Uri.TryCreate(written, UriKind.Absolute, out var uri) || uri.Scheme != MeepAddress.Scheme || string.IsNullOrEmpty(uri.Host))
            throw new FormatException($"{text} isn't a daemon's address: give a host, as in strawberry.local, a host and port, or meep://strawberry.local:7380.");
        var path = uri.AbsolutePath.Trim('/');
        if (path.Length > 0 && Uri.UnescapeDataString(path) != RaftHost.Inbox)
            throw new FormatException($"{text} names the inbox {path}; Raft's is {RaftHost.Inbox}, which is taken when none is given.");
        return new MeepAddress(uri.Host, uri.IsDefaultPort || uri.Port < 0 ? null : uri.Port, RaftHost.Inbox);
    }

    public async ValueTask DisposeAsync()
    {
        Clear();
        await _stopping.CancelAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    private sealed class Peer
    {
        private readonly RaftPeers _peers;
        private readonly CancellationTokenSource _stop;
        private readonly string _id;

        public Peer(RaftPeers peers, string id)
        {
            _peers = peers;
            _id = id;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(peers._stopping.Token);
            Queue = Channel.CreateBounded<Func<PeerFrame>>(new BoundedChannelOptions(RaftPeers.Queue) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
            _ = Task.Run(RunAsync);
        }

        public Channel<Func<PeerFrame>> Queue { get; }

        public volatile string Address = "";

        public volatile bool Connected;

        public volatile string? Problem;

        public void Stop()
        {
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Stopped already.
            }
        }

        private async Task RunAsync()
        {
            var token = _stop.Token;
            var wait = TimeSpan.FromMilliseconds(250);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var address = AddressOf(Address);
                    await using var link = await MeepLink.ConnectAsync(address, _peers._trust, _peers._selfId, _peers._clock, MaxBytes, token).ConfigureAwait(false);
                    if (link.Daemon is { } daemon && daemon != _id)
                        throw new InvalidOperationException($"{address} is daemon {daemon}, not member {_id}.");
                    Connected = true;
                    if (Problem is not null)
                        _peers._log($"[raft] connected to {_id} again");
                    Problem = null;
                    wait = TimeSpan.FromMilliseconds(250);
                    // Frames queued while it was down are stale: the next heartbeat makes up for them.
                    while (Queue.Reader.TryRead(out _))
                    {
                    }
                    await SendAsync(link, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
#pragma warning disable CA1031 // whatever goes wrong with one connection, it's tried again
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    if (exception.Message != Problem)
                        _peers._log($"[raft] can't send to {_id} at {Address}: {exception.Message}");
                    Problem = exception.Message;
                }
                finally
                {
                    Connected = false;
                }
                while (Queue.Reader.TryRead(out _))
                {
                }
                try
                {
                    await Task.Delay(wait, _peers._clock, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                wait = TimeSpan.FromMilliseconds(Math.Min(5000, wait.TotalMilliseconds * 2));
            }
            _stop.Dispose();
        }

        // Sends what's queued, several frames to a message when they've piled up, until the link drops. The other end
        // sends nothing back on this link but its close, which the read notices.
        private async Task SendAsync(MeepLink link, CancellationToken token)
        {
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
            var reading = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in link.ReceiveAsync(ending.Token).ConfigureAwait(false))
                    {
                        if (frame is CloseFrame close)
                        {
                            Problem = close.Why;
                            break;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or RecordingFormatException)
                {
                    // The link has gone.
                }
                await ending.CancelAsync().ConfigureAwait(false);
            }, CancellationToken.None);
            try
            {
                var batch = new List<PeerFrame>();
                while (await Queue.Reader.WaitToReadAsync(ending.Token).ConfigureAwait(false))
                {
                    batch.Clear();
                    while (batch.Count < 64 && Queue.Reader.TryRead(out var frame))
                        batch.Add(frame());
                    await link.SendAsync(batch, ending.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // The other end closed.
            }
            finally
            {
                await ending.CancelAsync().ConfigureAwait(false);
                await reading.ConfigureAwait(false);
            }
            if (!token.IsCancellationRequested)
                throw new IOException(Problem ?? "The connection closed.");
        }
    }

    /// <summary>Takes a connection to this daemon's <c>@raft</c>, and hands each Raft frame on, until it closes.</summary>
    public static async Task AcceptAsync(HttpContext http, string? binding, PeerTrust trust, string selfId, TimeProvider clock, Action<string> notice,
        Action<MeepLink, RaftFrame> received, Action<MeepLink, MachineFrame> asked, CancellationToken cancellationToken)
    {
        await using var link = await MeepLink.AcceptAsync(http, binding, RaftHost.Inbox, trust, selfId, clock, MaxBytes, notice, cancellationToken).ConfigureAwait(false);
        if (link is null)
            return;
        try
        {
            await foreach (var frame in link.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                switch (frame)
                {
                    case RaftFrame raft:
                        received(link, raft);
                        break;
                    case MachineFrame machine:
                        asked(link, machine);
                        break;
                    case CloseFrame:
                        return;
                    default:
                        await link.RefuseAsync($"A {frame.GetType().Name} came to {RaftHost.Inbox}, which takes only Raft frames and requests between members.").ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (RecordingFormatException exception)
        {
            notice($"closed a connection from {link.PeerKey} to {RaftHost.Inbox}: {exception.Message}");
            await link.RefuseAsync(exception.Message).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // It went away.
        }
    }
}

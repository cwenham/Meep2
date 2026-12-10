using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;

namespace Meep2.Daemon.Standby;

/// <summary>
/// Follows a standby pipeline's state from the member that runs it (standby.md, "Following"): connects to the leader's
/// <c>@standby</c> inbox, asks for frames from where its own folder is, takes a snapshot when it's too far behind, and
/// applies each frame to the pipeline's folder here, so the pipeline starts from it if this daemon takes over.
/// </summary>
internal sealed class StandbyFollower : IAsyncDisposable
{
    // How often the follower says where it is, at most, and after how many frames regardless.
    private static readonly TimeSpan AckEvery = TimeSpan.FromSeconds(1);
    private const int AckAfter = 64;

    private readonly StandbyHost _host;
    private readonly string _name;
    private readonly StateSettings _settings;
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;
    private StateFolder? _folder;
    private readonly StandbyFence _fence = new();

    public StandbyFollower(StandbyHost host, string name, StateSettings settings)
    {
        _host = host;
        _name = name;
        _settings = settings;
    }

    /// <summary>The member it follows, or last tried to.</summary>
    public string? Leader { get; private set; }

    /// <summary>The epoch of the last frame applied here.</summary>
    public long Epoch { get; private set; }

    /// <summary>The sequence number of the last frame applied here.</summary>
    public long Sequence { get; private set; }

    /// <summary>Why it isn't following now, for people; null while it is.</summary>
    public string? Problem { get; private set; }

    public void Start() => _running = Task.Run(RunAsync);

    private Action<string> Log => _host.Options.Log;

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            _folder = await OpenAsync(token).ConfigureAwait(false);
            (Epoch, Sequence) = (_folder.Epoch, _folder.Sequence);
            _fence.Observe(_folder.Epoch);
            var wait = TimeSpan.FromMilliseconds(250);
            while (!token.IsCancellationRequested)
            {
                var leadership = _host.Raft.Leadership;
                _fence.Observe(leadership.Term);
                if (leadership is not { Group: { } group, Leader: { } leader } || leader == _host.Options.DaemonId || leadership.Find(leader) is not { Address.Length: > 0 } member)
                {
                    await _host.ChangedOrAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    continue;
                }
                Leader = leader;
                try
                {
                    var why = await FollowAsync(group, member.Id, member.Address, member.Key, token).ConfigureAwait(false);
                    wait = TimeSpan.FromMilliseconds(250);
                    if (why != Problem && why is not null)
                        Log($"[{_name}] {why}");
                    Problem = why;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
#pragma warning disable CA1031 // whatever goes wrong with one connection, it's tried again
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    var why = $"can't follow {StandbyHost.NameOf(leadership, leader)}: {exception.Message}";
                    if (why != Problem)
                        Log($"[{_name}] {why}");
                    Problem = why;
                }
                await _host.ChangedOrAsync(wait, token).ConfigureAwait(false);
                wait = TimeSpan.FromMilliseconds(Math.Min(5000, wait.TotalMilliseconds * 2));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // the folder couldn't be opened: say so, and leave the pipeline waiting
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Problem = $"can't open its state folder: {exception.Message}";
            Log($"[{_name}] {Problem}");
        }
        finally
        {
            _folder?.Dispose();
            _folder = null;
        }
    }

    // The pipeline's folder, as a follower's: its epoch is the last frame's, not one more. The pipeline here may still
    // have it while it stops, so it's tried again until it's free.
    private async Task<StateFolder> OpenAsync(CancellationToken token)
    {
        var clock = _host.Options.Clock;
        var options = new StateFolderOptions
        {
            Follower = true,
            Sync = _settings.Sync,
            CompactAt = _settings.SnapshotBytes,
            Damaged = StateDamaged.CarryOn,
            Clock = clock,
            Build = new BuildOptions { Clock = clock, Vouched = true },
        };
        var told = false;
        while (true)
        {
            try
            {
                return StateFolder.Open(_settings.FolderFor(_name), options);
            }
            catch (StateFolderLockedException exception)
            {
                if (!told)
                    Log($"[{_name}] waits for its state folder to follow into: {exception.Message}");
                told = true;
                Problem = "waiting for its state folder";
                await Task.Delay(TimeSpan.FromMilliseconds(250), clock, token).ConfigureAwait(false);
            }
        }
    }

    // One connection to the leader: follows until the leader says it stops, leadership moves, or the link drops.
    // Returns why it ended, when that's worth saying.
    private async Task<string?> FollowAsync(string group, string leader, string address, string key, CancellationToken token)
    {
        var folder = _folder!;
        var clock = _host.Options.Clock;
        var at = AddressOf(address);
        await using var link = await MeepLink.ConnectAsync(at, _host.Options.Trust, _host.Options.DaemonId, clock, StandbyHost.MaxBytes, token).ConfigureAwait(false);
        if (link.Daemon is { } daemon && daemon != leader)
            throw new InvalidOperationException($"{at.Host} is daemon {daemon}, not the leader, {leader}.");
        if (key.Length > 0 && link.PeerKey != key)
            throw new InvalidOperationException($"{at.Host} proved itself with {link.PeerKey}, not the leader's key, {key}.");

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
        StandbyFrame Of(StandbyFrameKind kind, byte[] body) => new(group, _name, _fence.Seen, kind, body);
        await link.SendAsync([Of(StandbyFrameKind.Follow, StandbyWire.Position(folder.Epoch, folder.Sequence))], token).ConfigureAwait(false);
        Problem = null;

        // Says where it is every second, and gives up when leadership moves on.
        var acked = (folder.Epoch, folder.Sequence);
        var sinceAck = 0;
        var ackLock = new Lock();
        async Task AckAsync()
        {
            (long, long) now;
            lock (ackLock)
            {
                now = (folder.Epoch, folder.Sequence);
                if (now == acked)
                    return;
                acked = now;
                sinceAck = 0;
            }
            await link.SendAsync([Of(StandbyFrameKind.Ack, StandbyWire.Position(now.Item1, now.Item2))], ending.Token).ConfigureAwait(false);
        }
        var watching = Task.Run(async () =>
        {
            try
            {
                while (!ending.IsCancellationRequested)
                {
                    await _host.ChangedOrAsync(AckEvery, ending.Token).ConfigureAwait(false);
                    var leadership = _host.Raft.Leadership;
                    if (leadership.Leader != leader || leadership.Group != group)
                    {
                        await ending.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                    await AckAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
        }, CancellationToken.None);

        var parts = new List<byte[]>();
        byte[]? header = null;
        var expect = 0;
        try
        {
            await foreach (var received in link.ReceiveAsync(ending.Token).ConfigureAwait(false))
            {
                switch (received)
                {
                    case CloseFrame close:
                        return $"{StandbyHost.NameOf(_host.Raft.Leadership, leader)} closed: {close.Why}";

                    case StandbyFrame { Kind: StandbyFrameKind.NotActive } not:
                        // It stopped, or won't serve: say where this daemon got to, so a handover knows (Q581).
                        await AckAsync().ConfigureAwait(false);
                        return $"{StandbyHost.NameOf(_host.Raft.Leadership, leader)} isn't serving it: {StandbyWire.ReadText(not.Body)}";

                    case StandbyFrame frame when !Admit(frame.Term):
                        // A deposed leader: refuse its frames, and tell it (Q570).
                        var refusal = $"its term, {frame.Term}, is older than term {_fence.Seen}, which this daemon knows of";
                        await link.SendAsync([Of(StandbyFrameKind.Fenced, StandbyWire.Text(refusal))], token).ConfigureAwait(false);
                        return $"refused {StandbyHost.NameOf(_host.Raft.Leadership, leader)}'s frames: {refusal}";

                    case StandbyFrame { Kind: StandbyFrameKind.Snapshot } snapshot:
                        var (index, last, head, containers) = StandbyWire.ReadSnapshotPart(snapshot.Body);
                        if (index != expect)
                            return $"a snapshot's parts came out of order ({index} after {expect - 1})";
                        expect++;
                        header ??= head;
                        parts.AddRange(containers);
                        if (!last)
                            break;
                        if (header is null)
                            return "a snapshot came without its header";
                        var ticks = ShiftFor(leader, null);
                        var installed = ticks == 0 ? parts : [.. parts.Select(p => StateFrames.ShiftTimes(p, ticks))];
                        folder.Install(StateHeader.Decode(header), [.. installed.Select(p => (ReadOnlyMemory<byte>)p)]);
                        (Epoch, Sequence) = (folder.Epoch, folder.Sequence);
                        Log($"[{_name}] took a snapshot from {StandbyHost.NameOf(_host.Raft.Leadership, leader)}: {parts.Count} {(parts.Count == 1 ? "container" : "containers")}, through frame {folder.Sequence} of term {folder.Epoch}");
                        (parts, header, expect) = ([], null, 0);
                        await AckAsync().ConfigureAwait(false);
                        break;

                    case StandbyFrame { Kind: StandbyFrameKind.Frame } state:
                        var (sentMs, payload) = StandbyWire.ReadFrame(state.Body);
                        var shift = ShiftFor(leader, sentMs);
                        var result = folder.Follow(shift == 0 ? payload : StateFrames.ShiftFrame(payload, shift));
                        switch (result)
                        {
                            case FollowResult.Stale:
                                var stale = $"its frames are from an older term than {folder.Epoch}, the last this daemon applied";
                                await link.SendAsync([Of(StandbyFrameKind.Fenced, StandbyWire.Text(stale))], token).ConfigureAwait(false);
                                return $"refused {StandbyHost.NameOf(_host.Raft.Leadership, leader)}'s frames: {stale}";
                            case FollowResult.Gap:
                                // Missed one, or a container doesn't follow on: ask again from where it is, which brings a snapshot.
                                return $"a frame from {StandbyHost.NameOf(_host.Raft.Leadership, leader)} didn't follow on from frame {folder.Sequence} of term {folder.Epoch}; following again";
                        }
                        (Epoch, Sequence) = (folder.Epoch, folder.Sequence);
                        bool due;
                        lock (ackLock)
                            due = ++sinceAck >= AckAfter;
                        if (due)
                            await AckAsync().ConfigureAwait(false);
                        break;
                }
            }
            return $"{StandbyHost.NameOf(_host.Raft.Leadership, leader)} hung up";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null; // leadership moved: follow the new leader
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await watching.ConfigureAwait(false);
        }
    }

    // The fence (Q570): the term Raft is in now counts, as well as the terms of frames already taken.
    private bool Admit(long term)
    {
        _fence.Observe(_host.Raft.Leadership.Term);
        return _fence.Admit(term);
    }

    // How far to move the times in what the leader sent, in ticks: by the offset Raft measured between the clocks, or
    // failing that the frame's own stamp; nothing when they agree within ShiftFromMs (Q574).
    private long ShiftFor(string leader, long? sentMs)
    {
        var offset = _host.Raft.OffsetMs(leader) ?? (sentMs is { } sent ? sent - _host.Options.Clock.GetUtcNow().ToUnixTimeMilliseconds() : 0);
        return Math.Abs(offset) < _host.Options.ShiftFromMs ? 0 : -(long)(offset * TimeSpan.TicksPerMillisecond);
    }

    /// <summary>The address of a member's <c>@standby</c> inbox, from its address in the group.</summary>
    /// <exception cref="FormatException">It isn't one.</exception>
    public static MeepAddress AddressOf(string text)
    {
        var written = text.Contains("://", StringComparison.Ordinal) ? text : $"{MeepAddress.Scheme}://{text}";
        if (!Uri.TryCreate(written, UriKind.Absolute, out var uri) || uri.Scheme != MeepAddress.Scheme || string.IsNullOrEmpty(uri.Host))
            throw new FormatException($"{text} isn't a daemon's address.");
        return new MeepAddress(uri.Host, uri.IsDefaultPort || uri.Port < 0 ? null : uri.Port, StandbyHost.Inbox);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
        _stop.Dispose();
    }
}

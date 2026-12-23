using System.Collections.Concurrent;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Daemon.Raft;
using Meep2.Daemon.Standby;
using Meep2.Modules;
using Meep2.Raft;
using Meep2.Runtime;
using Meep2.SDK.Modules;
using Meep2.SDK.State;
using Microsoft.AspNetCore.Http;

namespace Meep2.Daemon.Merge;

/// <summary>What a daemon's merging needs from it.</summary>
/// <param name="DaemonId">The daemon's ID, which is its member ID in its group, and the ID its writes are made under.</param>
/// <param name="Trust">What proves who the daemon is to other daemons, and checks them.</param>
/// <param name="Log">The daemon's log.</param>
internal sealed record MergeHostOptions(string DaemonId, PeerTrust Trust, Action<string> Log)
{
    /// <summary>The daemon's clock.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>A member not heard from for this long is stood in for as an owner (<c>merge-away</c>, Q593).</summary>
    public TimeSpan Away { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often a member serving its state says it's there, when nothing has changed.</summary>
    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// A daemon's merging (merging.md): for each merged pipeline running here, pulls the state of every other member of
/// the group that runs it and merges it in, serves this daemon's to them at the <c>@merge</c> inbox, and says which
/// voter owns each key.
/// </summary>
internal sealed class MergeHost : IMergeGroup, IAsyncDisposable
{
    /// <summary>The daemon's inbox for merging.</summary>
    public const string Inbox = "@merge";

    private readonly MergeHostOptions _options;
    private readonly ConcurrentDictionary<string, Entry> _pipelines = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAsyncDisposable? _inbox;
    private int _toldAhead;

    public MergeHost(RaftHost raft, MergeHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(options);
        Raft = raft;
        _options = options;
        Clock = new HybridClock(options.Clock)
        {
            TooFarAhead = stamp =>
            {
                if (Interlocked.Exchange(ref _toldAhead, 1) == 0)
                    options.Log($"[merge] a member's clock stamp, {DateTimeOffset.FromUnixTimeMilliseconds(stamp.Ms):u}, is more than a day ahead of this daemon's clock, so it doesn't move it (Q589). Check the members' clocks.");
            },
        };
        raft.LeadershipChanged += OnLeadership;
    }

    /// <summary>The daemon's Raft host, which says who's in the group.</summary>
    public RaftHost Raft { get; }

    /// <summary>The daemon's hybrid clock, shared by every merged pipeline here (Q589).</summary>
    public HybridClock Clock { get; }

    internal MergeHostOptions Options => _options;

    internal CancellationToken Stopping => _stopping.Token;

    /// <summary>Takes other members at the daemon's <c>@merge</c> inbox, if it has a listen address.</summary>
    public void Start(MeepInboxes? inboxes)
    {
        if (inboxes is not null)
            _inbox = inboxes.Add(Inbox, AcceptAsync);
    }

    // ───── Pipelines merging here ─────

    /// <inheritdoc/>
    public MergeMembership Join(MergedPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var entry = new Entry(this, pipeline);
        if (_pipelines.TryGetValue(pipeline.Name, out var before))
            before.Stop();
        _pipelines[pipeline.Name] = entry;
        entry.Refresh(Raft.Leadership);
        if (Raft.Leadership.Group is null)
            pipeline.Notify("Merges with nothing yet: this daemon is in no group. It runs as it would alone until it joins one.");
        return new Membership(this, entry);
    }

    /// <inheritdoc/>
    public string? Describe(string pipeline)
    {
        if (!_pipelines.TryGetValue(pipeline, out var entry))
            return null;
        var leadership = Raft.Leadership;
        if (leadership.Group is null)
            return "merging with nothing: this daemon is in no group";
        var peers = entry.Pullers.Values.ToList();
        if (peers.Count == 0)
            return "merging with nothing: no other member runs in the group";
        var connected = peers.Where(p => p.Connected).Select(p => StandbyHost.NameOf(leadership, p.Member)).ToList();
        var missing = peers.Where(p => !p.Connected).Select(p => StandbyHost.NameOf(leadership, p.Member)).ToList();
        return connected.Count == 0 ? $"merging with none yet, of {string.Join(", ", missing)}"
            : missing.Count == 0 ? $"merging with {string.Join(", ", connected)}"
            : $"merging with {string.Join(", ", connected)}; not with {string.Join(", ", missing)}";
    }

    private void OnLeadership(RaftLeadership leadership)
    {
        foreach (var entry in _pipelines.Values)
            entry.Refresh(leadership);
        Signal();
    }

    private Task Changed
    {
        get
        {
            lock (_lock)
                return _changed.Task;
        }
    }

    private void Signal()
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Waits for the group to change, or for <paramref name="most"/>.</summary>
    internal async Task ChangedOrAsync(TimeSpan most, CancellationToken cancellationToken)
    {
        try
        {
            await Changed.WaitAsync(most, _options.Clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    // ───── Serving other members ─────

    private async Task AcceptAsync(HttpContext http, string? binding)
    {
        var token = _stopping.Token;
        await using var link = await MeepLink.AcceptAsync(http, binding, Inbox, _options.Trust, _options.DaemonId, _options.Clock, StandbyHost.MaxBytes,
            notice => _options.Log($"[merge] {notice}"), token).ConfigureAwait(false);
        if (link is null)
            return;
        var frames = link.ReceiveAsync(token).GetAsyncEnumerator(token);
        try
        {
            if (!await frames.MoveNextAsync().ConfigureAwait(false) || frames.Current is not StandbyFrame { Kind: StandbyFrameKind.Follow } join)
            {
                await link.RefuseAsync($"{Inbox} takes a follow first.").ConfigureAwait(false);
                return;
            }
            await ServeAsync(link, join, frames, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException or RecordingFormatException or InvalidOperationException)
        {
            // It went away, sent what can't be read, or the pipeline stopped meanwhile.
        }
        finally
        {
            await frames.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(MeepLink link, StandbyFrame join, IAsyncEnumerator<PeerFrame> frames, CancellationToken token)
    {
        var leadership = Raft.Leadership;
        var member = leadership.Members.FirstOrDefault(m => m.Key == link.PeerKey);

        async Task NotActiveAsync(string why)
        {
            await link.SendAsync([new StandbyFrame(join.Group, join.Pipeline, 0, StandbyFrameKind.NotActive, StandbyWire.Text(why))], token).ConfigureAwait(false);
            await link.CloseAsync(why).ConfigureAwait(false);
        }

        // Only a member of the group, known by the key it proved, may merge with this daemon (Q600).
        if (leadership.Group is null || join.Group != leadership.Group || member is null)
        {
            await NotActiveAsync($"this daemon's group is {leadership.Group ?? "none"}, and the daemon asking isn't a member of it").ConfigureAwait(false);
            return;
        }
        if (!_pipelines.TryGetValue(join.Pipeline, out var entry))
        {
            await NotActiveAsync($"this daemon doesn't run {join.Pipeline} merged now").ConfigureAwait(false);
            return;
        }
        var hash = StandbyWire.ReadText(join.Body);
        var another = $"this daemon runs another text of {join.Pipeline}, so they don't merge until the texts are the same (Q599)";
        if (hash != entry.Pipeline.TextHash)
        {
            await NotActiveAsync(another).ConfigureAwait(false);
            return;
        }

        // The text may have changed since, so what's served is checked too, by the text its files are numbered by. A
        // change after this ends the reader (StateFeed.Restart).
        using var reader = await entry.Pipeline.Feed.JoinAsync(-1, -1, token).ConfigureAwait(false);
        if (hash != reader.Snapshot?.Header.TextHash)
        {
            await NotActiveAsync(another).ConfigureAwait(false);
            return;
        }
        Interlocked.Increment(ref entry.Serving);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reading = Task.Run(async () =>
        {
            try
            {
                while (await frames.MoveNextAsync().ConfigureAwait(false))
                {
                    if (frames.Current is CloseFrame)
                        return;
                }
            }
            catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException or RecordingFormatException)
            {
            }
            finally
            {
                await ending.CancelAsync().ConfigureAwait(false);
            }
        }, CancellationToken.None);
        try
        {
            StandbyFrame Of(StandbyFrameKind kind, byte[] body) => new(join.Group, join.Pipeline, 0, kind, body);
            long NowMs() => _options.Clock.GetUtcNow().ToUnixTimeMilliseconds();

            // The whole state first, as its files hold it: the snapshot, then the frames after it (Q590).
            var snapshot = reader.Snapshot;
            var parts = StandbyWire.Parts([.. (snapshot?.Containers ?? []).Where(chunk => !StateFrames.IsSetAside(chunk, out _))]).ToList();
            for (var i = 0; i < parts.Count; i++)
                await link.SendAsync([Of(StandbyFrameKind.Snapshot, StandbyWire.SnapshotPartOf(i, i == parts.Count - 1, i == 0 ? snapshot?.Header.Encode() ?? [] : null, parts[i]))], ending.Token).ConfigureAwait(false);
            foreach (var frame in reader.CatchUp)
                await link.SendAsync([Of(StandbyFrameKind.Frame, StandbyWire.Frame(NowMs(), frame))], ending.Token).ConfigureAwait(false);

            // Then each frame as it's written, with a heartbeat when nothing changes, so the member knows this one is there.
            while (true)
            {
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(ending.Token);
                beat.CancelAfter(_options.Heartbeat);
                bool read;
                ReadOnlyMemory<byte> next;
                try
                {
                    (read, next) = await reader.ReadAsync(beat.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ending.IsCancellationRequested)
                {
                    await link.SendAsync([Of(StandbyFrameKind.Ack, [])], ending.Token).ConfigureAwait(false);
                    continue;
                }
                if (!read)
                    break;
                await link.SendAsync([Of(StandbyFrameKind.Frame, StandbyWire.Frame(NowMs(), next))], ending.Token).ConfigureAwait(false);
            }
            var why = reader.EndedBecause ?? $"{join.Pipeline} stopped here";
            await link.SendAsync([Of(StandbyFrameKind.NotActive, StandbyWire.Text(why))], ending.Token).ConfigureAwait(false);
            await link.CloseAsync(why).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The member went away.
        }
        finally
        {
            Interlocked.Decrement(ref entry.Serving);
            await ending.CancelAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(false);
        }
    }

    // ───── What it reports ─────

    /// <summary>Each merged pipeline here, with the members it merges with (Q601).</summary>
    public IReadOnlyList<MergeStatus> Status()
    {
        var leadership = Raft.Leadership;
        var now = _options.Clock.GetUtcNow();
        return [.. _pipelines.Values.OrderBy(e => e.Pipeline.Name, StringComparer.Ordinal).Select(entry => new MergeStatus(entry.Pipeline.Name)
        {
            Note = Describe(entry.Pipeline.Name),
            Serving = Volatile.Read(ref entry.Serving),
            Peers = [.. entry.Pullers.Values.OrderBy(p => p.Member, StringComparer.Ordinal).Select(p => new MergePeerStatus(p.Member, StandbyHost.NameOf(leadership, p.Member))
            {
                Connected = p.Connected,
                HeardMsAgo = p.Heard is { } heard ? (long)(now - heard).TotalMilliseconds : null,
                Merged = p.Merged,
                Problem = p.Problem,
                Owner = leadership.Find(p.Member)?.Role == MemberRole.Voter,
            })],
        })];
    }

    public async ValueTask DisposeAsync()
    {
        Raft.LeadershipChanged -= OnLeadership;
        if (_inbox is not null)
            await _inbox.DisposeAsync().ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var entry in _pipelines.Values)
            await entry.StopAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    // ───── What it keeps for each pipeline ─────

    /// <summary>A merged pipeline running here, and the members it pulls from.</summary>
    internal sealed class Entry(MergeHost host, MergedPipeline pipeline)
    {
        private readonly Lock _lock = new();
        private volatile StateOwners? _owners;
        private bool _stopped;

        public MergedPipeline Pipeline { get; } = pipeline;

        public int Serving;

        /// <summary>A puller for each other member, by its ID.</summary>
        public ConcurrentDictionary<string, MergePuller> Pullers { get; } = new(StringComparer.Ordinal);

        /// <summary>Who acts on each key: the group's voters, with those not heard from lately stood in for (Q592, Q593).</summary>
        public StateOwners Owners => _owners ?? StateOwners.Alone(host._options.DaemonId);

        /// <summary>Starts pulling from members that joined, and stops for those that left.</summary>
        public void Refresh(RaftLeadership leadership)
        {
            List<MergePuller> gone = [];
            lock (_lock)
            {
                if (_stopped)
                    return;
                var self = host._options.DaemonId;
                if (leadership.Group is null || leadership.Problem is not null)
                {
                    _owners = StateOwners.Alone(self);
                    gone.AddRange(Pullers.Values);
                    Pullers.Clear();
                }
                else
                {
                    var voters = leadership.Members.Where(m => m.Role == MemberRole.Voter).Select(m => m.Id).ToList();
                    _owners = new StateOwners(self, voters, Reachable);
                    var others = leadership.Members.Where(m => m.Id != self && m.Role != MemberRole.Learner && m.Address.Length > 0).ToList();
                    foreach (var member in others)
                    {
                        if (Pullers.TryGetValue(member.Id, out var held) && held.Address == member.Address && held.Key == member.Key && held.Group == leadership.Group)
                            continue;
                        if (held is not null)
                            gone.Add(held);
                        var puller = new MergePuller(host, Pipeline, leadership.Group, member.Id, member.Address, member.Key);
                        Pullers[member.Id] = puller;
                        puller.Start();
                    }
                    foreach (var id in Pullers.Keys.Where(id => others.All(m => m.Id != id)).ToList())
                    {
                        if (Pullers.TryRemove(id, out var left))
                            gone.Add(left);
                    }
                }
            }
            foreach (var puller in gone)
                _ = puller.DisposeAsync().AsTask();
        }

        // Whether a member has been heard from lately, by the puller that pulls its state (Q593). One not heard from yet
        // is given merge-away from when the puller started, as daemons start at different times, so they don't each
        // stand in for every key while they connect.
        private bool Reachable(string member) =>
            Pullers.TryGetValue(member, out var puller) && host._options.Clock.GetUtcNow() - (puller.Heard ?? puller.Started) < host._options.Away;

        public void Stop() => _ = StopAsync();

        public async Task StopAsync()
        {
            List<MergePuller> all;
            lock (_lock)
            {
                _stopped = true;
                all = [.. Pullers.Values];
                Pullers.Clear();
            }
            foreach (var puller in all)
                await puller.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Membership(MergeHost host, Entry entry) : MergeMembership
    {
        public override string Replica => host._options.DaemonId;

        public override StateOwners Owners => entry.Owners;

        public override HybridClock Clock => host.Clock;

        public override void Dispose()
        {
            host._pipelines.TryRemove(new KeyValuePair<string, Entry>(entry.Pipeline.Name, entry));
            entry.Stop();
        }
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Daemon.Raft;
using Meep2.Modules;
using Meep2.Raft;
using Meep2.Runtime;
using Meep2.SDK.Modules;
using Microsoft.AspNetCore.Http;

namespace Meep2.Daemon.Standby;

/// <summary>What a daemon's standby needs from it.</summary>
/// <param name="DaemonId">The daemon's ID, which is its member ID in its group.</param>
/// <param name="Trust">What proves who the daemon is to other daemons, and checks them.</param>
/// <param name="Log">The daemon's log.</param>
internal sealed record StandbyHostOptions(string DaemonId, PeerTrust Trust, Action<string> Log)
{
    /// <summary>The daemon's clock.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>How long a planned handover waits for the member taking over to have the last frames (Q581).</summary>
    public TimeSpan HandOverWithin { get; init; } = DefaultHandOverWithin;

    /// <summary>What <see cref="HandOverWithin"/> is unless set.</summary>
    public static readonly TimeSpan DefaultHandOverWithin = TimeSpan.FromSeconds(5);

    /// <summary>
    /// As the daemon stops, how long the handover has besides <see cref="HandOverWithin"/>, for the group to elect the
    /// member taking over, before the daemon stops without it.
    /// </summary>
    public static readonly TimeSpan ElectWithin = TimeSpan.FromSeconds(10);

    /// <summary>Clocks within this of the leader's are taken as agreeing, and times in frames aren't moved (Q574).</summary>
    public double ShiftFromMs { get; init; } = 50;
}

/// <summary>
/// A daemon's standby (standby.md): says when each standby pipeline may run here, follows the leader's state for those
/// that may not, and serves the pipelines it runs to the other members at its <c>@standby</c> inbox.
/// </summary>
internal sealed class StandbyHost : IStandbyGroup, IAsyncDisposable
{
    /// <summary>The daemon's inbox for standby's followers.</summary>
    public const string Inbox = "@standby";

    /// <summary>The longest frame either way: a container of a snapshot can be large, and goes whole.</summary>
    public const int MaxBytes = 96 * 1024 * 1024;

    private readonly StandbyHostOptions _options;
    private readonly ConcurrentDictionary<string, Entry> _pipelines = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _fencedTerm;
    private volatile string? _handingTo;
    private IAsyncDisposable? _inbox;

    public StandbyHost(RaftHost raft, StandbyHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(options);
        Raft = raft;
        _options = options;
        raft.LeadershipChanged += OnLeadership;
        raft.BeforeHandOver = HandOverAsync;
        raft.AfterHandOver = () =>
        {
            _handingTo = null;
            Signal();
        };
    }

    /// <summary>The daemon's Raft host, which says who leads.</summary>
    public RaftHost Raft { get; }

    internal StandbyHostOptions Options => _options;

    internal CancellationToken Stopping => _stopping.Token;

    /// <summary>Takes followers at the daemon's <c>@standby</c> inbox, if it has a listen address.</summary>
    public void Start(MeepInboxes? inboxes)
    {
        if (inboxes is not null)
            _inbox = inboxes.Add(Inbox, AcceptAsync);
    }

    // ───── When a standby pipeline runs here ─────

    /// <inheritdoc/>
    public async Task<StandbyLease> ActiveAsync(string pipeline, StateSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(settings);
        var entry = _pipelines.GetOrAdd(pipeline, name => new Entry(name));
        entry.Settings = settings;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var changed = Changed;
                var leadership = Raft.Leadership;
                if (Eligible(leadership, out var term, out var why))
                {
                    await entry.StopFollowingAsync().ConfigureAwait(false);
                    var lease = new Lease(this, entry, term);
                    entry.Active = lease;
                    entry.Note = null;
                    // Leadership may have moved while the follower stopped: the lease is lost at once if so.
                    if (!Holds(lease, Raft.Leadership))
                        lease.Lose(Why(Raft.Leadership), closeFeed: true);
                    return lease; // the pipeline says it runs here
                }
                if (why != entry.Note)
                    _options.Log($"[{pipeline}] stands by: {why}");
                entry.Note = why;
                if (Following(leadership))
                    entry.Follow(this);
                else
                    await entry.StopFollowingAsync().ConfigureAwait(false);
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await entry.StopFollowingAsync().ConfigureAwait(false);
            if (entry.Active is null)
                _pipelines.TryRemove(new KeyValuePair<string, Entry>(pipeline, entry));
            throw;
        }
    }

    // Whether a standby pipeline may run here now, and in which term; or why not.
    private bool Eligible(RaftLeadership leadership, out long? term, out string why)
    {
        term = null;
        why = "";
        if (leadership.Problem is { } problem)
        {
            why = $"Raft isn't running here ({problem}), so it waits";
            return false;
        }
        if (leadership.Group is null)
            return true;
        if (leadership.Self == MemberRole.Witness)
        {
            why = "this daemon is a witness, which never runs standby pipelines";
            return false;
        }
        if (leadership.Self is null)
        {
            why = "this daemon isn't a member of its group yet";
            return false;
        }
        if (_handingTo is { } to)
        {
            why = $"this daemon is handing leadership to {NameOf(leadership, to)}";
            return false;
        }
        if (!leadership.LeadsHere)
        {
            why = leadership.Leader is null ? "the group has no leader yet"
                : leadership.Leader == _options.DaemonId ? "this daemon has just been elected, and waits for its first entry to commit"
                : $"following {NameOf(leadership, leadership.Leader)}";
            return false;
        }
        if (leadership.Term <= Interlocked.Read(ref _fencedTerm))
        {
            why = $"a follower knows of a newer term than {leadership.Term}";
            return false;
        }
        term = leadership.Term;
        return true;
    }

    // Whether this daemon should follow the leader's state now: it's a member, not a witness, and another leads.
    private bool Following(RaftLeadership leadership) =>
        leadership is { Group: not null, Problem: null, Leader: { } leader } && leadership.Self is not (null or MemberRole.Witness) && leader != _options.DaemonId
        && leadership.Find(leader) is { Address.Length: > 0 };

    // Whether a lease still holds under this leadership.
    private bool Holds(Lease lease, RaftLeadership leadership) => lease.Term is { } term
        ? leadership is { Problem: null, LeadsHere: true, Group: not null } && leadership.Term == term && leadership.Self is not MemberRole.Witness && _handingTo is null
        : leadership.Group is null && leadership.Problem is null;

    private string Why(RaftLeadership leadership) =>
        leadership.Group is not null && leadership.Problem is null && leadership.Leader is { } leader && leader != _options.DaemonId
            ? $"{NameOf(leadership, leader)} leads the group now, in term {leadership.Term}"
            : leadership.Problem is { } problem ? $"Raft stopped here: {problem}"
            : _handingTo is { } to ? $"this daemon is handing leadership to {NameOf(leadership, to)}"
            : "this daemon no longer leads its group";

    private void OnLeadership(RaftLeadership leadership)
    {
        foreach (var entry in _pipelines.Values)
        {
            if (entry.Active is { } lease && !Holds(lease, leadership))
                lease.Lose(Why(leadership), closeFeed: true);
        }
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

    internal void Signal()
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Waits for leadership to change, or for <paramref name="most"/>.</summary>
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

    // A follower says it knows of a newer term than this daemon's lease: it stops at once, and won't run again in that
    // term (Q570).
    internal void Fenced(Entry entry, long term, string why)
    {
        InterlockedMax(ref _fencedTerm, term);
        if (entry.Active is { } lease)
        {
            _options.Log($"[{entry.Name}] {why}, so it stops here");
            lease.Lose(why, closeFeed: true);
        }
        Signal();
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long seen;
        while ((seen = Interlocked.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    /// <inheritdoc/>
    public string? Describe(string pipeline)
    {
        if (!_pipelines.TryGetValue(pipeline, out var entry))
            return null;
        if (entry.Active is not null)
            return null;
        if (entry.Follower is { Leader: { } leader } follower)
        {
            var leadership = Raft.Leadership;
            var where = follower.Sequence > 0 ? $", at frame {follower.Sequence.ToString(CultureInfo.InvariantCulture)} of term {follower.Epoch.ToString(CultureInfo.InvariantCulture)}" : "";
            return follower.Problem is { } problem ? $"following {NameOf(leadership, leader)}{where}: {problem}" : $"following {NameOf(leadership, leader)}{where}";
        }
        return entry.Note;
    }

    /// <summary>A member, as people know it: its host, from its address, or the start of its ID.</summary>
    internal static string NameOf(RaftLeadership leadership, string id) =>
        leadership.Find(id) is { Address.Length: > 0 } member && Uri.TryCreate(member.Address, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : id.Length > 8 ? id[..8] : id;

    // ───── Serving followers ─────

    private async Task AcceptAsync(HttpContext http, string? binding)
    {
        var token = _stopping.Token;
        await using var link = await MeepLink.AcceptAsync(http, binding, Inbox, _options.Trust, _options.DaemonId, _options.Clock, MaxBytes,
            notice => _options.Log($"[standby] {notice}"), token).ConfigureAwait(false);
        if (link is null)
            return;
        var frames = link.ReceiveAsync(token).GetAsyncEnumerator(token);
        try
        {
            if (!await frames.MoveNextAsync().ConfigureAwait(false) || frames.Current is not StandbyFrame { Kind: StandbyFrameKind.Follow } follow)
            {
                await link.RefuseAsync($"{Inbox} takes a follow first.").ConfigureAwait(false);
                return;
            }
            await ServeAsync(link, follow, frames, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException or RecordingFormatException)
        {
            // It went away, or sent what can't be read.
        }
        finally
        {
            await frames.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(MeepLink link, StandbyFrame follow, IAsyncEnumerator<PeerFrame> frames, CancellationToken token)
    {
        var leadership = Raft.Leadership;
        var member = leadership.Members.FirstOrDefault(m => m.Key == link.PeerKey);
        var entry = _pipelines.GetValueOrDefault(follow.Pipeline);
        var lease = entry?.Active;
        var term = lease?.Term ?? 0;

        async Task NotActiveAsync(string why)
        {
            await link.SendAsync([new StandbyFrame(follow.Group, follow.Pipeline, leadership.Term, StandbyFrameKind.NotActive, StandbyWire.Text(why))], token).ConfigureAwait(false);
            await link.CloseAsync(why).ConfigureAwait(false);
        }

        // Only a member of the group, known by the key it proved, may follow; and not a witness (Q577, Q579).
        if (leadership.Group is null || follow.Group != leadership.Group || member is null)
        {
            await NotActiveAsync($"this daemon's group is {leadership.Group ?? "none"}, and the daemon asking isn't a member of it").ConfigureAwait(false);
            return;
        }
        if (member.Role == MemberRole.Witness)
        {
            await NotActiveAsync("a witness doesn't follow standby pipelines").ConfigureAwait(false);
            return;
        }
        if (entry is null || lease?.Feed is not { IsClosed: false } feed)
        {
            await NotActiveAsync(leadership.Leader != _options.DaemonId ? "this daemon doesn't lead the group"
                : entry is null ? $"this daemon doesn't run {follow.Pipeline}, so it runs nowhere"
                : $"{follow.Pipeline} isn't running here now").ConfigureAwait(false);
            return;
        }
        if (follow.Term > term)
        {
            Fenced(entry, follow.Term, $"{NameOf(leadership, member.Id)} knows of term {follow.Term}, newer than this daemon's {term}");
            await NotActiveAsync($"this daemon's term, {term}, is older than the follower's").ConfigureAwait(false);
            return;
        }

        var (epoch, sequence) = StandbyWire.ReadPosition(follow.Body);
        using var reader = await feed.JoinAsync(epoch, sequence, token).ConfigureAwait(false);
        var seen = entry.Followers.AddOrUpdate(member.Id, _ => new FollowerSeen(epoch, sequence, _options.Clock.GetUtcNow()), (_, _) => new FollowerSeen(epoch, sequence, _options.Clock.GetUtcNow()));
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reading = Task.Run(async () =>
        {
            try
            {
                while (await frames.MoveNextAsync().ConfigureAwait(false))
                {
                    switch (frames.Current)
                    {
                        case StandbyFrame { Kind: StandbyFrameKind.Ack } ack:
                            var (e, s) = StandbyWire.ReadPosition(ack.Body);
                            entry.Followers[member.Id] = new FollowerSeen(e, s, _options.Clock.GetUtcNow());
                            break;
                        case StandbyFrame { Kind: StandbyFrameKind.Fenced } fenced:
                            Fenced(entry, fenced.Term, $"{NameOf(leadership, member.Id)} refused its frames: {StandbyWire.ReadText(fenced.Body)}");
                            return;
                        case CloseFrame:
                            return;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException or RecordingFormatException)
            {
                // It went away.
            }
            finally
            {
                await ending.CancelAsync().ConfigureAwait(false);
            }
        }, CancellationToken.None);
        try
        {
            StandbyFrame Of(StandbyFrameKind kind, byte[] body) => new(follow.Group, follow.Pipeline, term, kind, body);
            long NowMs() => _options.Clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (reader.Snapshot is { } snapshot)
            {
                var parts = StandbyWire.Parts(snapshot.Containers).ToList();
                for (var i = 0; i < parts.Count; i++)
                    await link.SendAsync([Of(StandbyFrameKind.Snapshot, StandbyWire.SnapshotPartOf(i, i == parts.Count - 1, i == 0 ? snapshot.Header.Encode() : null, parts[i]))], ending.Token).ConfigureAwait(false);
            }
            foreach (var frame in reader.CatchUp)
                await link.SendAsync([Of(StandbyFrameKind.Frame, StandbyWire.Frame(NowMs(), frame))], ending.Token).ConfigureAwait(false);
            while (true)
            {
                var (read, frame) = await reader.ReadAsync(ending.Token).ConfigureAwait(false);
                if (!read)
                    break;
                await link.SendAsync([Of(StandbyFrameKind.Frame, StandbyWire.Frame(NowMs(), frame))], ending.Token).ConfigureAwait(false);
            }
            var why = reader.EndedBecause ?? (feed.IsClosed ? $"{follow.Pipeline} stopped here" : "it ended");
            await link.SendAsync([Of(StandbyFrameKind.NotActive, StandbyWire.Text(why))], ending.Token).ConfigureAwait(false);
            if (reader.EndedBecause is { } cut)
                _options.Log($"[{follow.Pipeline}] cut {NameOf(leadership, member.Id)} off: {cut}; it catches up again");
            // The follower acknowledges the last frames, then closes: its acknowledgements are what a handover waits for.
            await reading.WaitAsync(TimeSpan.FromSeconds(2), _options.Clock, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException && !token.IsCancellationRequested)
        {
            // The follower went away, or refused the frames.
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(false);
            var last = entry.Followers.GetValueOrDefault(member.Id) ?? seen;
            entry.Gone[member.Id] = last;
            entry.Followers.TryRemove(new KeyValuePair<string, FollowerSeen>(member.Id, last));
        }
    }

    // ───── Handing over ─────

    // Before this daemon hands leadership on (meep raft lead, or stopping): its standby pipelines stop, and it waits
    // for the member taking over to acknowledge their last frames (Q581).
    private async Task<string?> HandOverAsync(string target, CancellationToken cancellationToken)
    {
        var leadership = Raft.Leadership;
        _handingTo = target;
        var active = _pipelines.Values.Where(e => e.Active is not null).ToList();
        if (active.Count == 0)
            return null;
        var name = NameOf(leadership, target);
        foreach (var entry in active)
            entry.Active?.Lose($"this daemon is handing leadership to {name}", closeFeed: false);
        var started = _options.Clock.GetTimestamp();
        var within = _options.HandOverWithin;
        try
        {
            await Task.WhenAll(active.Select(e => e.Finished)).WaitAsync(within, _options.Clock, cancellationToken).ConfigureAwait(false);
            while (active.Any(e => !e.Has(target)))
            {
                if (_options.Clock.GetElapsedTime(started) > within)
                    throw new TimeoutException();
                await Task.Delay(TimeSpan.FromMilliseconds(20), _options.Clock, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            var missing = active.Where(e => !e.Has(target)).Select(e => e.Name).ToList();
            _options.Log($"[standby] {name} hadn't acknowledged the last frames of {string.Join(", ", missing)} within {within.TotalSeconds:0} seconds; handing over anyway");
            return $"Stopped {Count(active.Count)} here; {name} hadn't acknowledged the last frames of {string.Join(", ", missing)} within {within.TotalSeconds:0} seconds, so what changed since may be lost.";
        }
        return string.Create(CultureInfo.InvariantCulture, $"Stopped {Count(active.Count)} here, and {name} has their last frames, after {_options.Clock.GetElapsedTime(started).TotalMilliseconds:0} ms.");

        static string Count(int n) => n == 1 ? "1 standby pipeline" : $"{n} standby pipelines";
    }

    /// <summary>
    /// As the daemon stops: if it leads and runs standby pipelines, hands leadership to the voter furthest along, so a
    /// follower takes over without losing anything (Q581).
    /// </summary>
    public async Task StopAsync()
    {
        var leadership = Raft.Leadership;
        var active = _pipelines.Values.Where(e => e.Active is not null).ToList();
        if (!leadership.LeadsHere || active.Count == 0)
            return;
        var best = leadership.Members
            .Where(m => m.Id != _options.DaemonId && m.Role == MemberRole.Voter)
            .Select(m => (Member: m, Seen: active.Select(e => e.Followers.GetValueOrDefault(m.Id)).ToList()))
            .Where(c => c.Seen.Any(s => s is not null))
            .OrderByDescending(c => c.Seen.Count(s => s is not null))
            .ThenByDescending(c => c.Seen.Sum(s => s?.Sequence ?? 0))
            .Select(c => c.Member)
            .FirstOrDefault();
        if (best is null)
            return;
        using var limit = new CancellationTokenSource(_options.HandOverWithin + StandbyHostOptions.ElectWithin);
        try
        {
            var change = await Raft.LeadAsync(best.Id, limit.Token).ConfigureAwait(false);
            _options.Log($"[standby] as this daemon stops: {string.Join(" ", change.Steps)}");
        }
        catch (Exception exception) when (exception is DaemonException or OperationCanceledException or TimeoutException)
        {
            _options.Log($"[standby] couldn't hand leadership to {NameOf(leadership, best.Id)} as this daemon stops: {exception.Message}");
        }
    }

    // ───── What it reports ─────

    /// <summary>Each standby pipeline, as this daemon sees it (Q582).</summary>
    public IReadOnlyList<StandbyStatus> Status()
    {
        var leadership = Raft.Leadership;
        var now = _options.Clock.GetUtcNow();
        return [.. _pipelines.Values.OrderBy(e => e.Name, StringComparer.Ordinal).Select(entry =>
        {
            if (entry.Active is { } lease)
            {
                var feed = lease.Feed;
                return new StandbyStatus(entry.Name, "active")
                {
                    Term = lease.Term,
                    Epoch = feed?.Epoch,
                    Sequence = feed?.Sequence,
                    Followers = [.. entry.Followers.Select(f => new StandbyFollowerStatus(f.Key, NameOf(leadership, f.Key))
                    {
                        Epoch = f.Value.Epoch,
                        Sequence = f.Value.Sequence,
                        Behind = feed is null ? null : f.Value.Epoch == feed.Epoch ? Math.Max(0, feed.Sequence - f.Value.Sequence) : null,
                        AckedMsAgo = (long)(now - f.Value.At).TotalMilliseconds,
                    })],
                };
            }
            var follower = entry.Follower;
            return new StandbyStatus(entry.Name, follower?.Leader is not null && follower.Problem is null ? "following" : "waiting")
            {
                Leader = follower?.Leader is { } leader ? NameOf(leadership, leader) : null,
                Epoch = follower?.Epoch,
                Sequence = follower?.Sequence,
                Note = Describe(entry.Name),
            };
        })];
    }

    public async ValueTask DisposeAsync()
    {
        Raft.LeadershipChanged -= OnLeadership;
        if (_inbox is not null)
            await _inbox.DisposeAsync().ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var entry in _pipelines.Values)
            await entry.StopFollowingAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    // ───── What it keeps for each pipeline ─────

    /// <summary>Where a follower was last known to be.</summary>
    internal sealed record FollowerSeen(long Epoch, long Sequence, DateTimeOffset At);

    /// <summary>A standby pipeline this daemon has: its lease while it runs here, or its follower while it doesn't.</summary>
    internal sealed class Entry(string name)
    {
        private readonly Lock _lock = new();
        private StandbyFollower? _follower;

        public string Name { get; } = name;

        public volatile StateSettings? Settings;

        public volatile Lease? Active;

        public volatile string? Note;

        /// <summary>Followers being served, by member ID, with where each last said it was.</summary>
        public ConcurrentDictionary<string, FollowerSeen> Followers { get; } = new(StringComparer.Ordinal);

        /// <summary>Where followers that went away were last, by member ID: for a handover that waits for them.</summary>
        public ConcurrentDictionary<string, FollowerSeen> Gone { get; } = new(StringComparer.Ordinal);

        /// <summary>Where the last lease's frames ended, once its pipeline finished.</summary>
        public (long Epoch, long Sequence)? Final { get; set; }

        /// <summary>Completes when the pipeline running under the lease now finishes.</summary>
        public Task Finished { get; set; } = Task.CompletedTask;

        public StandbyFollower? Follower
        {
            get
            {
                lock (_lock)
                    return _follower;
            }
        }

        /// <summary>Whether a member has acknowledged the last frame the pipeline wrote here.</summary>
        public bool Has(string member)
        {
            if (Final is not { } final)
                return false;
            var seen = Followers.GetValueOrDefault(member) ?? Gone.GetValueOrDefault(member);
            return seen is not null && (seen.Epoch > final.Epoch || (seen.Epoch == final.Epoch && seen.Sequence >= final.Sequence));
        }

        public void Follow(StandbyHost host)
        {
            lock (_lock)
            {
                if (_follower is not null || Settings is not { } settings)
                    return;
                _follower = new StandbyFollower(host, Name, settings);
                _follower.Start();
            }
        }

        public async Task StopFollowingAsync()
        {
            StandbyFollower? follower;
            lock (_lock)
                (follower, _follower) = (_follower, null);
            if (follower is not null)
                await follower.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The lease a standby pipeline runs under here.</summary>
    internal sealed class Lease : StandbyLease
    {
        private readonly StandbyHost _host;
        private readonly Entry _entry;
        private readonly CancellationTokenSource _lost = new();
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private string? _why;
        private bool _disposed;

        public Lease(StandbyHost host, Entry entry, long? term)
        {
            _host = host;
            _entry = entry;
            Term = term;
            entry.Finished = _finished.Task;
            entry.Final = null;
            entry.Gone.Clear();
        }

        public override long? Term { get; }

        public override CancellationToken Lost => _lost.Token;

        public override string? LostBecause => _why;

        public StateFeed? Feed { get; private set; }

        public override void Serve(StateFeed feed)
        {
            ArgumentNullException.ThrowIfNull(feed);
            Feed = feed;
            if (_lost.IsCancellationRequested && _why is not null && !_keepFeed)
                feed.Close();
        }

        private bool _keepFeed;

        /// <summary>Takes the lease away: the pipeline stops. Its followers are cut off unless it's a handover, when they get its last frames.</summary>
        public void Lose(string why, bool closeFeed)
        {
            lock (_lock)
            {
                if (_disposed || _why is not null)
                    return;
                _why = why;
                _keepFeed = !closeFeed;
            }
            if (closeFeed)
                Feed?.Close();
            _lost.Cancel();
        }

        public override void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }
            if (Feed is { } feed)
                _entry.Final = (feed.Epoch, feed.Sequence);
            if (_entry.Active == this)
                _entry.Active = null;
            _lost.Dispose();
            _finished.TrySetResult();
            _host.Signal();
        }
    }
}

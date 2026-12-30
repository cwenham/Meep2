using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Codec.Machines;
using Meep2.Raft;
using Meep2.SDK.Machines;
using Meep2.SDK.Modules;
using Microsoft.AspNetCore.Http;

namespace Meep2.Daemon.Raft;

/// <summary>What a daemon's Raft host needs from it.</summary>
/// <param name="Folder">Raft's folder, <c>~/.meep/raft</c> (Q529).</param>
/// <param name="DaemonId">The daemon's ID, which is its member ID (Q513).</param>
/// <param name="Trust">What proves who the daemon is to other daemons, and checks them.</param>
/// <param name="Key">The key ID of the daemon's peer identity, or null if it has none yet.</param>
/// <param name="Listen">The daemon's listen address (https://host:port), if it has one.</param>
/// <param name="Log">The daemon's log.</param>
internal sealed record RaftHostOptions(string Folder, string DaemonId, PeerTrust Trust, Func<string?> Key, string? Listen, Action<string> Log)
{
    /// <summary>The daemon's clock: steady timestamps for ticks, its wall clock for the stamps that measure offsets.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Whether to take invitations to join a group (<c>raft-join</c>, Q517).</summary>
    public bool Join { get; init; } = true;

    /// <summary>Whether to sync the log after each write (always, outside tests, Q524).</summary>
    public bool Sync { get; init; } = true;

    /// <summary>Whether to log every frame sent and taken, for finding faults: MEEP_RAFT_TRACE=1.</summary>
    public bool Trace { get; init; } = Environment.GetEnvironmentVariable("MEEP_RAFT_TRACE") is "1" or "true";

    /// <summary>How often the node is ticked.</summary>
    public int TickMs { get; init; } = 50;
}

/// <summary>
/// Who leads this daemon's group now, as standby needs to know it (standby.md, "Who is active"). The leader and term
/// are those of the last <see cref="Ready"/> saved and applied here, so a crash can't take them back (Q999).
/// </summary>
/// <param name="Group">The group's ID, or null when the daemon is in none.</param>
/// <param name="Leader">The member that leads, if one is known.</param>
/// <param name="Term">The term this daemon is in.</param>
/// <param name="LeadsHere">Whether this daemon leads, and an entry of its term (its no-op) is committed and applied here.</param>
/// <param name="Self">This daemon's own role in the group, if it's a member.</param>
/// <param name="Members">The group's members.</param>
/// <param name="Problem">Why Raft isn't running here, if it isn't.</param>
internal sealed record RaftLeadership(string? Group, string? Leader, long Term, bool LeadsHere, MemberRole? Self, IReadOnlyList<Member> Members, string? Problem)
{
    /// <summary>A daemon in no group.</summary>
    public static readonly RaftLeadership None = new(null, null, 0, false, null, [], null);

    /// <summary>A member, by its ID.</summary>
    public Member? Find(string? id) => id is null ? null : Members.FirstOrDefault(m => m.Id == id);
}

/// <summary>
/// Runs this daemon's member of its Raft group (raft.md): ticks the node on the daemon's steady clock, saves, sends and
/// applies what each <see cref="Ready"/> asks, in that order, takes Raft frames at the daemon's <c>@raft</c> inbox, and
/// answers <c>meep raft</c>. Everything that touches the node runs on one loop.
/// </summary>
internal sealed class RaftHost : IAsyncDisposable
{
    /// <summary>The daemon's inbox for Raft (Q465).</summary>
    public const string Inbox = "@raft";

    private const string GroupFile = "group";

    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    private readonly RaftHostOptions _options;
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private readonly RaftPeers _peers;
    private readonly Dictionary<string, RaftClock> _clocks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);

    // Groups this daemon has left since it started: their leaders' last messages, sent so a removed member learns it was
    // removed, aren't an invitation to join again.
    private readonly HashSet<string> _left = new(StringComparer.Ordinal);
    private readonly Guid _client = Guid.NewGuid();
    private readonly SortedSet<long> _outstanding = [];
    private readonly Dictionary<long, TaskCompletionSource<AppliedEntry>> _proposals = [];
    private readonly Dictionary<long, TaskCompletionSource<long>> _reads = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<MachineAnswer>> _asks = new();
    private long _askId;
    private readonly List<(long Index, TaskCompletionSource Done)> _applying = [];
    private readonly List<(Func<Configuration, bool> Done, TaskCompletionSource<Configuration> Waiter)> _configurations = [];

    private RaftDisk? _disk;
    // The Ready being saved off the loop, if one is; the term last saved; and the save, to wait for before closing.
    private Ready? _saving;
    private long _savedTerm;
    private Task _saved = Task.CompletedTask;
    private RaftNode? _node;
    private ReplicatedState? _state;
    private RaftNotesTopic? _notes;
    private volatile RaftMachinesTopic? _machines;
    private Configuration _applied = Configuration.Empty;
    // Who led, and what this daemon was doing, as of the last Ready that's done. The node may have moved on since.
    private SoftState _soft;
    private string? _group;
    private string? _problem;
    private long _serial;
    private long _readId;
    private long _saves;
    private long _saveTicks;
    private long _ticks;
    // The leader the log last named. It's behind the node by a save, so ask _node.Leader who leads.
    private string? _loggedLeader;
    private IAsyncDisposable? _inbox;
    private Task _loop = Task.CompletedTask;
    private Task _ticker = Task.CompletedTask;

    public RaftHost(RaftHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _peers = new RaftPeers(options.DaemonId, options.Trust, options.Clock, options.Log);
    }

    /// <summary>Raised on the loop when the leader or the term changes: for step 6's standby and its fences (Q527).</summary>
    public event Action<SoftState>? LeaderChanged;

    private volatile RaftLeadership _leadership = RaftLeadership.None;

    /// <summary>Who leads the group now, as this daemon knows it.</summary>
    public RaftLeadership Leadership => _leadership;

    /// <summary>Raised, on the loop, whenever <see cref="Leadership"/> changes. Handlers must be quick.</summary>
    public event Action<RaftLeadership>? LeadershipChanged;

    // Works out who leads again, and says so if it changed. Run on the loop. An entry of this daemon's own term is
    // applied after everything from the terms before it, so once one is, this daemon knows all that was committed.
    private void UpdateLeadership()
    {
        RaftLeadership now = _node is { } node
            ? new RaftLeadership(_group, _problem is null ? _soft.Leader : null, _soft.Term,
                _problem is null && _soft.Role == RaftRole.Leader && _state?.Term == _soft.Term,
                node.Configuration.Find(_options.DaemonId)?.Role, node.Configuration.Members, _problem)
            : RaftLeadership.None with { Problem = _problem };
        var before = _leadership;
        if (before.Group == now.Group && before.Leader == now.Leader && before.Term == now.Term && before.LeadsHere == now.LeadsHere
            && before.Self == now.Self && before.Problem == now.Problem && before.Members.SequenceEqual(now.Members))
            return;
        _leadership = now;
        LeadershipChanged?.Invoke(now);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> _offsets = new(StringComparer.Ordinal);

    /// <summary>How far a member's clock is ahead of this one's, in milliseconds, as last measured (Q525); null if it hasn't been.</summary>
    public double? OffsetMs(string member) => _offsets.TryGetValue(member, out var offset) ? offset : null;

    /// <summary>
    /// Run before this daemon, as leader, hands leadership to another member (<c>meep raft lead</c>): standby stops its
    /// pipelines and waits for the member to have their last frames (standby.md, Q581).
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? BeforeHandOver { get; set; }

    /// <summary>Run once leadership has been handed on, or handing it on failed.</summary>
    public Action? AfterHandOver { get; set; }

    /// <summary>Run off the loop just before a <see cref="Ready"/> is saved, for tests: one can hold a save up, as a slow disk does.</summary>
    internal Action<Ready>? Saving { get; set; }

    /// <summary>
    /// Opens Raft's folder if it holds a group, starts the loop, and takes Raft frames at <paramref name="inboxes"/>, if
    /// the daemon has a listen address.
    /// </summary>
    public void Start(MeepInboxes? inboxes)
    {
        if (RaftDisk.Exists(_options.Folder))
        {
            try
            {
                Open(RaftDisk.Open(_options.Folder, _options.Sync));
            }
            catch (Exception exception) when (exception is RaftDamagedException or StateFolderLockedException or IOException or InvalidOperationException)
            {
                _problem = exception.Message;
                _options.Log($"[raft] isn't running: {exception.Message}{(exception is RaftDamagedException ? " Forget it with: meep raft leave --force" : "")}");
            }
        }
        if (inboxes is not null)
            _inbox = inboxes.Add(Inbox, AcceptAsync);
        _loop = Task.Run(RunAsync);
        _ticker = Task.Run(TickAsync);
    }

    // ───── The loop ─────

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                // What else is waiting is done too before the node's Ready is taken, so proposals and frames that
                // arrived together share one save and one sync, as etcd's do.
                Do(work);
                for (var taken = 1; taken < MaxBatch && _work.Reader.TryRead(out var next); taken++)
                    Do(next);
                Do(() =>
                {
                    if (_problem is null)
                        Drain();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    // The most work done between two saves.
    private const int MaxBatch = 1024;

    private void Do(Action work)
    {
        try
        {
            work();
        }
        catch (IOException exception)
        {
            // A member that can't save mustn't carry on: what it would send next could promise what it hasn't kept.
            Fail($"Raft stopped: its log couldn't be written: {exception.Message}");
        }
    }

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.TickMs), _options.Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
                _work.Writer.TryWrite(Tick);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private void Tick()
    {
        if (_node is null || _problem is not null)
            return;
        _node.Tick();
        _ticks++;
        // Once a second: the leader promotes learners that have caught up, and offsets far apart are noticed.
        if (_ticks % Math.Max(1, 1000 / _options.TickMs) == 0)
        {
            PromoteCaughtUp();
            NoticeClocks();
        }
    }

    // Does what the node asks, until it asks nothing more or waits for a sync. A Ready that must be synced is saved off
    // the loop, so frames and proposals that arrive meanwhile are taken into the node, and go into the next save
    // together, as etcd's asynchronous writes do. The leader sends its appends while it saves (§10.2.1 of Ongaro's
    // thesis): the node counts its own entries towards a commit only once they're saved.
    private void Drain()
    {
        if (_node is null || _disk is null || _state is null || _saving is not null)
            return;
        while (true)
        {
            // Before each Ready, not once there are no more: while entries keep coming, there's always another.
            Settle(_node, _disk, _state);
            if (!_node.HasReady)
                return;
            var ready = _node.TakeReady();
            if (ready.MustSync)
            {
                var early = ready.Messages.ToLookup(SendsBeforeSave);
                Send([.. early[true]]);
                _saving = ready;
                var (disk, after) = (_disk, early[false].ToList());
                _saved = Task.Run(() => Save(disk, ready, after));
                return;
            }
            if (ready.HardState is not null)
                _disk.Save(ready);
            Finish(ready, ready.Messages);
        }
    }

    // What the host does besides, between one Ready and the next, when nothing is being saved: keeps its connections
    // and Leadership in step, and compacts the log. The node may hold more by now than has been saved.
    private void Settle(RaftNode node, RaftDisk disk, ReplicatedState state)
    {
        _peers.Update(node.Configuration, node.Role == RaftRole.Leader ? node.Followers.Keys : null);
        UpdateLeadership();
        // What's applied here falls short of the node's when it has just taken the leader's snapshot, not yet saved.
        if (disk.WantsCompaction && node.Applied > node.SnapshotIndex && state.Index == node.Applied)
        {
            node.Compact(node.Applied, state.Save());
            // Only what was saved: what came since goes with the term it's of, in the next save.
            disk.NewGeneration(node.Snapshot, node.Entries(node.SnapshotIndex + 1, node.Saved));
        }
    }

    // Off the loop: saves and syncs a Ready, then hands the rest of it back to the loop.
    private void Save(RaftDisk disk, Ready ready, IReadOnlyList<RaftMessage> after)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            Saving?.Invoke(ready);
            disk.Save(ready);
        }
#pragma warning disable CA1031 // any failure to save stops Raft here, as one on the loop would
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _work.Writer.TryWrite(() =>
            {
                if (_saving != ready)
                    return;
                _saving = null;
                Fail($"Raft stopped: its log couldn't be written: {exception.Message}");
            });
            return;
        }
        var took = Stopwatch.GetTimestamp() - started;
        _work.Writer.TryWrite(() =>
        {
            if (_saving != ready)
                return;
            _saving = null;
            _saveTicks += took;
            _saves++;
            _savedTerm = ready.HardState?.Term ?? _savedTerm;
            if (_problem is not null || _node is null)
                return;
            Finish(ready, after);
            Drain();
        });
    }

    // Whether a message can go before the Ready it came in is saved: only a leader's appends, heartbeats and
    // snapshots, in a term already on disk. Answers and votes promise what's saved, so they wait.
    private bool SendsBeforeSave(RaftMessage message) =>
        _node is { Role: RaftRole.Leader } && message.Term == _savedTerm
        && message.Kind is MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot;

    // Does the rest of what a saved Ready asks: sends, applies, answers reads, and advances the node.
    private void Finish(Ready ready, IReadOnlyList<RaftMessage> messages)
    {
        Send(messages);
        if (ready.Snapshot is { } snapshot)
        {
            _state!.Restore(snapshot);
            Applied(snapshot.Meta.Configuration);
        }
        foreach (var entry in ready.Committed)
            Apply(entry);
        foreach (var read in ready.Reads)
        {
            if (_reads.Remove(read.RequestId, out var waiter))
                waiter.TrySetResult(read.Index);
        }
        _node!.Advance();
        if (ready.Soft is { } soft)
        {
            _soft = soft;
            SoftChanged(soft);
        }
        ReleaseApplied();
    }

    // Waits for a save in flight, before the log is closed.
    private void WaitForSave()
    {
        try
        {
            _saved.Wait();
        }
        catch (AggregateException)
        {
            // Its failure has been handed to the loop.
        }
        _saving = null;
    }

    private void Send(IReadOnlyList<RaftMessage> messages)
    {
        if (messages.Count == 0 || _group is null)
            return;
        var now = _options.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var ticks = _options.Clock.GetTimestamp();
        var reply = _node?.Configuration.Find(_options.DaemonId)?.Address ?? "";
        foreach (var to in messages.GroupBy(m => m.To))
        {
            var (echo, held) = ClockOf(to.Key).LastFrame is { } last
                ? (last.Sent, (long)_options.Clock.GetElapsedTime(last.ArrivedTicks, ticks).TotalMilliseconds)
                : (0L, 0L);
            // Encoded on the member's own connection, so the loop doesn't encode for every follower in turn.
            var (group, batch) = (_group, to.ToList());
            var queued = _peers.Send(to.Key, () => new RaftFrame(group, now, echo, held, RaftWire.WriteBatch(batch), reply));
            if (_options.Trace)
                _options.Log($"[raft] → {to.Key}{(queued ? "" : " (dropped)")}: {string.Join("; ", to)}");
        }
    }

    private void Apply(Entry entry)
    {
        var applied = _state!.Apply(entry);
        if (entry.Kind == EntryKind.Configuration && entry.Configuration is { } configuration)
            Applied(configuration);
        if (entry.Client is { } stamp && stamp.Client == _client && _proposals.Remove(stamp.Serial, out var waiter))
        {
            _outstanding.Remove(stamp.Serial);
            waiter.TrySetResult(applied);
        }
    }

    private void Applied(Configuration configuration)
    {
        var wasMember = _applied.Find(_options.DaemonId) is not null;
        _applied = configuration;
        for (var i = _configurations.Count - 1; i >= 0; i--)
        {
            if (_configurations[i].Done(configuration))
            {
                _configurations[i].Waiter.TrySetResult(configuration);
                _configurations.RemoveAt(i);
            }
        }
        // A member removed from the group stops once that's applied: it has nobody to talk to. A daemon that has just
        // joined applies the configurations from before it was added, which don't name it: that isn't a removal.
        if (wasMember && _node is not null && configuration.Find(_options.DaemonId) is null && _node.Configuration.Find(_options.DaemonId) is null)
            _options.Log($"[raft] this daemon was removed from group {_group}; forget it with: meep raft leave");
    }

    private void ReleaseApplied()
    {
        for (var i = _applying.Count - 1; i >= 0; i--)
        {
            if (_state!.Index >= _applying[i].Index)
            {
                _applying[i].Done.TrySetResult();
                _applying.RemoveAt(i);
            }
        }
    }

    private void SoftChanged(SoftState soft)
    {
        if (soft.Leader != _loggedLeader)
        {
            _loggedLeader = soft.Leader;
            _options.Log(soft.Leader is null
                ? $"[raft] has no leader in term {soft.Term}"
                : soft.Leader == _options.DaemonId ? $"[raft] this daemon leads, in term {soft.Term}" : $"[raft] {soft.Leader} leads, in term {soft.Term}");
        }
        LeaderChanged?.Invoke(soft);
    }

    // A learner added to become a voter or witness is made one once its log is within an election timeout of the
    // leader's: here, within as many entries as the leader appended in the last one, or ten at least (Q520).
    private void PromoteCaughtUp()
    {
        if (_node is not { Role: RaftRole.Leader, CommittedInTerm: true } node)
            return;
        foreach (var member in node.Configuration.Members)
        {
            if (member is not { Role: MemberRole.Learner, Becomes: { } becomes } || becomes == MemberRole.Learner)
                continue;
            if (node.Followers.TryGetValue(member.Id, out var progress) && progress.State == "replicate" && progress.Match >= Math.Max(1, node.LastIndex - 10))
            {
                var result = node.ChangeMembers(node.Configuration.With(member with { Role = becomes, Becomes = null }));
                if (result.Outcome == ProposeOutcome.Appended)
                    _options.Log($"[raft] {member.Id} has caught up, and is made a {Describe(becomes)}");
                return; // one change at a time
            }
        }
    }

    private void NoticeClocks()
    {
        var now = NowMs;
        foreach (var (id, clock) in _clocks)
        {
            if (clock.Best(now) is not { } best)
                continue;
            _offsets[id] = best.OffsetMs;
            var off = Math.Abs(best.OffsetMs) > RaftClock.Noticeable.TotalMilliseconds;
            if (off != clock.OffNoticed)
            {
                clock.OffNoticed = off;
                _options.Log(off
                    ? $"[raft] {id}'s clock is {Math.Abs(best.OffsetMs) / 1000:0.#} seconds {(best.OffsetMs > 0 ? "ahead of" : "behind")} this one's (round trip {best.TripMs:0} ms)"
                    : $"[raft] {id}'s clock is within a second of this one's again");
            }
        }
    }

    // ───── Frames from other members ─────

    private Task AcceptAsync(HttpContext http, string? binding) =>
        RaftPeers.AcceptAsync(http, binding, _options.Trust, _options.DaemonId, _options.Clock, notice => _options.Log($"[raft] {notice}"), Received, Asked, _stopping.Token);

    // On a connection's own thread: reads the frame's messages, so each connection decodes its own, and hands them to
    // the loop with when they arrived.
    private void Received(MeepLink link, RaftFrame frame)
    {
        var arrived = _options.Clock.GetTimestamp();
        var wall = _options.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var key = link.PeerKey;
        var daemon = link.Daemon;
        IReadOnlyList<RaftMessage> messages;
        try
        {
            messages = RaftWire.ReadBatch(frame.Batch);
        }
        catch (RecordingFormatException exception)
        {
            _work.Writer.TryWrite(() => NoticeOnce($"unreadable:{key}", $"dropped Raft messages from {key} that can't be read: {exception.Message}"));
            return;
        }
        _work.Writer.TryWrite(() => Take(key, daemon, frame, messages, arrived, wall));
    }

    private void Take(string key, string? daemon, RaftFrame frame, IReadOnlyList<RaftMessage> messages, long arrived, long wall)
    {
        if (_problem is not null)
            return;
        if (_options.Trace)
            _options.Log($"[raft] ← {daemon} ({key}): {string.Join("; ", messages)}");
        if (_node is null && !Invited(frame, messages, key, daemon))
            return;
        if (frame.Group != _group)
        {
            NoticeOnce($"group:{key}:{frame.Group}", $"dropped Raft messages from {daemon ?? key} for group {frame.Group}; this daemon is in {_group}");
            return;
        }
        var configuration = _node!.Configuration;
        var from = configuration.Members.FirstOrDefault(m => m.Key == key)?.Id ?? daemon;
        if (from is not null)
            ClockOf(from).Heard(frame.Sent, frame.Echo, frame.Held, NowMs, wall, arrived);
        // A daemon just invited learns where its leader is from the log; until then, from the frame.
        if (daemon is not null && configuration.Find(daemon) is null && frame.Reply.Length > 0 && !configuration.Contains(_options.DaemonId))
            _peers.Reach(daemon, frame.Reply);
        foreach (var message in messages)
        {
            if (message.To != _options.DaemonId)
                continue;
            // On a connection that proved key K, only the member whose key is K is read (Q513).
            if (configuration.Find(message.From) is { Key: { Length: > 0 } memberKey } && memberKey != key)
            {
                NoticeOnce($"key:{key}:{message.From}", $"dropped Raft messages claiming to be from {message.From} on a connection that proved {key}, not {memberKey}");
                continue;
            }
            if (configuration.Find(message.From) is null && message.From != daemon)
                continue;
            _node.Step(message);
        }
    }

    // A daemon in no group takes the first messages a group's leader sends it as an invitation, if it takes them (Q517).
    private bool Invited(RaftFrame frame, IReadOnlyList<RaftMessage> messages, string key, string? daemon)
    {
        var lead = messages.FirstOrDefault(m => m.To == _options.DaemonId && m.From == daemon && m.Kind is MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot);
        if (lead is null || _left.Contains(frame.Group))
            return false;
        if (!_options.Join)
        {
            NoticeOnce($"invite:{frame.Group}", $"refused an invitation from {daemon} ({key}) to join group {frame.Group}, as raft-join is refuse");
            return false;
        }
        if (_problem is not null)
            return false;
        try
        {
            if (Directory.Exists(_options.Folder))
                Directory.Delete(_options.Folder, recursive: true);
            var disk = RaftDisk.Create(_options.Folder, RaftStart.New(Configuration.Empty), _options.Sync);
            File.WriteAllText(Path.Combine(_options.Folder, GroupFile), frame.Group);
            Open(disk);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            NoticeOnce($"join:{frame.Group}", $"couldn't join group {frame.Group}: {exception.Message}");
            return false;
        }
        _options.Log($"[raft] joined group {frame.Group}, invited by {daemon} ({key})");
        return true;
    }

    // ───── Starting and stopping the node ─────

    private void Open(RaftDisk disk)
    {
        var groupPath = Path.Combine(_options.Folder, GroupFile);
        if (!File.Exists(groupPath))
        {
            disk.Dispose();
            throw new RaftDamagedException($"{groupPath} is missing, so the group this daemon is in isn't known.");
        }
        _group = File.ReadAllText(groupPath).Trim();
        _disk = disk;
        _savedTerm = disk.Hard.Term;
        _notes = new RaftNotesTopic();
        _machines = new RaftMachinesTopic();
        _state = new ReplicatedState([_notes, _machines]);
        _state.Restore(disk.Start.Snapshot);
        _applied = disk.Start.Snapshot.Meta.Configuration;
        _node = new RaftNode(new RaftOptions { Id = _options.DaemonId, Random = new Random(), TickMs = _options.TickMs }, disk.Start);
        _soft = _node.Soft;
        _peers.Update(_node.Configuration);
        _loggedLeader = null;
        _options.Log($"[raft] is in group {_group}, as {Describe(_node.Configuration.Find(_options.DaemonId)?.Role)}, from entry {_node.LastIndex} of term {_node.Term}");
        UpdateLeadership();
    }

    private void Close()
    {
        _peers.Clear();
        WaitForSave();
        _disk?.Dispose();
        _disk = null;
        _node = null;
        _state = null;
        _notes = null;
        _machines = null;
        _group = null;
        _loggedLeader = null;
        _applied = Configuration.Empty;
        _clocks.Clear();
        _offsets.Clear();
        FailWaiters("this daemon left the group");
        UpdateLeadership();
    }

    private void Fail(string why)
    {
        _problem = why;
        _options.Log($"[raft] {why}");
        _peers.Clear();
        FailWaiters(why);
        UpdateLeadership();
    }

    private void FailWaiters(string why)
    {
        var error = new DaemonException(503, why);
        // Whoever was waiting may have given up already: the exceptions are observed here so none goes unseen.
        foreach (var waiter in _proposals.Values)
            _ = waiter.TrySetException(error) ? waiter.Task.Exception : null;
        foreach (var waiter in _reads.Values)
            _ = waiter.TrySetException(error) ? waiter.Task.Exception : null;
        foreach (var (_, done) in _applying)
            _ = done.TrySetException(error) ? done.Task.Exception : null;
        foreach (var (_, waiter) in _configurations)
            _ = waiter.TrySetException(error) ? waiter.Task.Exception : null;
        _proposals.Clear();
        _outstanding.Clear();
        _reads.Clear();
        _applying.Clear();
        _configurations.Clear();
    }

    // ───── What meep raft asks ─────

    /// <summary>The group as this daemon sees it.</summary>
    public Task<RaftStatus> StatusAsync() => OnLoopAsync(Status);

    /// <summary>Makes a group of one: this daemon.</summary>
    public Task<RaftStatus> InitAsync(RaftInitRequest request) => OnLoopAsync(() =>
    {
        if (_node is not null)
            throw new DaemonException(409, $"This daemon is in group {_group} already. Leave it first with: meep raft leave");
        if (_problem is not null)
            throw new DaemonException(409, $"Raft isn't running here: {_problem}");
        var key = _options.Key() ?? throw new DaemonException(409, "This daemon has no peer identity to prove who it is to other members. Make one with: meep trust peer");
        var address = request.Address ?? DefaultAddress()
            ?? throw new DaemonException(409, "Other daemons reach a member at the daemon's listen address, and this daemon has none. Set listen in its settings, or give --address.");
        MeepAddress where;
        try
        {
            where = RaftPeers.AddressOf(address);
        }
        catch (FormatException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
        var timing = new GroupTiming(request.HeartbeatMs ?? GroupTiming.Default.HeartbeatMs, request.ElectionMs ?? GroupTiming.Default.ElectionMs);
        if (timing.HeartbeatMs < _options.TickMs || timing.ElectionMs < 3 * timing.HeartbeatMs)
            throw new DaemonException(400, $"The heartbeat must be at least {_options.TickMs} ms, and the election timeout at least three heartbeats.");
        var configuration = new Configuration([new Member(_options.DaemonId, MemberRole.Voter, where.Signed, key)], timing);
        if (Directory.Exists(_options.Folder))
            Directory.Delete(_options.Folder, recursive: true);
        var disk = RaftDisk.Create(_options.Folder, RaftStart.New(configuration), _options.Sync);
        File.WriteAllText(Path.Combine(_options.Folder, GroupFile), Guid.NewGuid().ToString("N"));
        Open(disk);
        return Status();
    });

    /// <summary>
    /// Adds a daemon: connects to it to learn its ID and key, adds it as a learner, and waits for the leader to make it a
    /// voter or witness once it has caught up (Q520), saying each step.
    /// </summary>
    public async Task<RaftChange> AddAsync(RaftAddRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var steps = new List<string>();
        await OnLoopAsync(() =>
        {
            InGroup();
            return 0;
        }).ConfigureAwait(false);
        MeepAddress address;
        try
        {
            address = RaftPeers.AddressOf(request.Address);
        }
        catch (FormatException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
        string id, key;
        try
        {
            await using var link = await MeepLink.ConnectAsync(address, _options.Trust, _options.DaemonId, _options.Clock, RaftPeers.MaxBytes, cancellationToken).ConfigureAwait(false);
            id = link.Daemon ?? throw new DaemonException(502, $"{address} didn't say which daemon it is.");
            key = link.PeerKey;
        }
        catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException or InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            throw new DaemonException(502, $"Couldn't reach {address}: {exception.Message}", steps);
        }
        steps.Add($"Reached {address.Signed}: daemon {id}, proving key {key}.");
        var role = request.Witness ? MemberRole.Witness : MemberRole.Voter;
        var now = await OnLoopAsync(() => _applied).ConfigureAwait(false);
        if (now.Find(id) is { } existing && existing.Role == role)
        {
            steps.Add($"It's a {Describe(role)} already.");
            return new RaftChange(steps, await StatusAsync().ConfigureAwait(false));
        }
        if (now.Find(id) is null || now.Find(id)!.Becomes != role)
        {
            var learner = new Member(id, MemberRole.Learner, address.Signed, key, role);
            await ChangeAsync(c => c.With(learner), c => c.Find(id) is { } m && (m.Role == role || m.Becomes == role), cancellationToken).ConfigureAwait(false);
            steps.Add($"Added as a learner; the leader sends it the log, and makes it a {Describe(role)} once it has caught up.");
        }
        await WaitForAsync(c => c.Find(id)?.Role == role, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        steps.Add($"It has caught up, and is a {Describe(role)}.");
        return new RaftChange(steps, await StatusAsync().ConfigureAwait(false));
    }

    /// <summary>Removes a member, by its ID or the start of it.</summary>
    public async Task<RaftChange> RemoveAsync(string member, CancellationToken cancellationToken)
    {
        var steps = new List<string>();
        var id = await OnLoopAsync(() => MemberNamed(member)).ConfigureAwait(false);
        await ChangeAsync(c => c.Without(id), c => c.Find(id) is null, cancellationToken).ConfigureAwait(false);
        steps.Add($"Removed {id}.");
        return new RaftChange(steps, await StatusAsync().ConfigureAwait(false));
    }

    /// <summary>
    /// Hands leadership to a voter, by its ID or the start of it, and waits until it leads (§3.10). Only the leader can:
    /// it brings the voter up to date, then tells it to start an election at once.
    /// </summary>
    public async Task<RaftChange> LeadAsync(string member, CancellationToken cancellationToken)
    {
        var steps = new List<string>();
        var (target, handing) = await OnLoopAsync(() =>
        {
            var id = MemberNamed(member);
            return (id, id != _options.DaemonId && _node is { Role: RaftRole.Leader });
        }).ConfigureAwait(false);
        if (!handing || BeforeHandOver is not { } before)
            return await HandOverAsync(member, steps, cancellationToken).ConfigureAwait(false);
        try
        {
            if (await before(target, cancellationToken).ConfigureAwait(false) is { } step)
                steps.Add(step);
            return await HandOverAsync(member, steps, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            AfterHandOver?.Invoke();
        }
    }

    private async Task<RaftChange> HandOverAsync(string member, List<string> steps, CancellationToken cancellationToken)
    {
        var (id, already, within) = await OnLoopAsync(() =>
        {
            var id = MemberNamed(member);
            var within = TimeSpan.FromMilliseconds(2 * _node!.Configuration.Timing.ElectionMs);
            if (_node.Leader == id)
                return (id, true, within);
            var result = _node.TransferTo(id);
            return result.Outcome switch
            {
                ProposeOutcome.NoLeader => throw new DaemonException(409, result.Leader is { } leader
                    ? $"Only the leader can hand leadership on. Run this on the daemon that leads: {leader}."
                    : "The group has no leader to hand leadership on."),
                ProposeOutcome.Refused => throw new DaemonException(409, $"Leadership can't be handed to {id}: {result.Why}."),
                _ => (id, false, within),
            };
        }).ConfigureAwait(false);
        var started = _options.Clock.GetTimestamp();
        // Until Leadership names the member, not only the node, which knows a save sooner: once this returns, standby is
        // let go (AfterHandOver), and while Leadership still named this daemon it would start its pipelines here again.
        while (id != _options.DaemonId && await OnLoopAsync(() => _leadership.Leader).ConfigureAwait(false) != id)
        {
            if (_options.Clock.GetElapsedTime(started) > within)
                throw new DaemonException(504, $"{id} didn't take over within {within.TotalSeconds:0} seconds, so this daemon leads on. Is it reachable? See: meep raft status");
            await Task.Delay(TimeSpan.FromMilliseconds(20), _options.Clock, cancellationToken).ConfigureAwait(false);
        }
        steps.Add(already
            ? $"{id} leads already."
            : string.Create(CultureInfo.InvariantCulture, $"{id} leads, after {_options.Clock.GetElapsedTime(started).TotalMilliseconds:0} ms."));
        return new RaftChange(steps, await StatusAsync().ConfigureAwait(false));
    }

    // The member a command names, by its ID or the start of it. Run on the loop.
    private string MemberNamed(string member)
    {
        InGroup();
        var matches = _applied.Members.Where(m => m.Id == member || m.Id.StartsWith(member, StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            1 => matches[0].Id,
            0 => throw new DaemonException(404, $"No member of group {_group} is {member}."),
            _ => throw new DaemonException(400, $"{member} could be any of {string.Join(", ", matches.Select(m => m.Id))}."),
        };
    }

    /// <summary>Writes a note to the group's log, and waits for it to be applied here.</summary>
    public async Task<RaftNote> NoteAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetByteCount(text) > RaftNotesTopic.MaxBytes)
            throw new DaemonException(413, $"A note can be at most {RaftNotesTopic.MaxBytes} bytes.");
        var command = RaftNotesTopic.Command(_options.DaemonId, _options.Clock.GetUtcNow().UtcDateTime, text);
        var applied = await ProposeCommandAsync(RaftNotesTopic.TopicName, command, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return await OnLoopAsync(() => _notes!.Notes.LastOrDefault(n => n.Index == applied.Entry.Index)
            ?? new RaftNote(applied.Entry.Index, _options.DaemonId, _options.Clock.GetUtcNow().UtcDateTime, text)).ConfigureAwait(false);
    }

    // ───── Machines (change-check.md) ─────

    /// <summary>Whether this daemon is in a group whose log it can use now: if not, its machines are its own.</summary>
    public bool InGroupNow => _machines is not null && _problem is null;

    /// <summary>The group's ID, or null when this daemon is in none.</summary>
    public string? GroupId => _group;

    /// <summary>Where a machine is, as this daemon has applied the group's log, or null; also null when it's in no group.</summary>
    public MachineRecord? ReadMachine(MachineKey key) => _machines?.Read(key);

    /// <summary>Which model a model's name means, as this daemon has applied the group's log.</summary>
    public ModelDeclared? DeclaredModel(string model) => _machines?.Declared(model);

    /// <summary>Every machine of the group, as this daemon has applied its log; empty when it's in no group.</summary>
    public IReadOnlyList<KeyValuePair<MachineKey, MachineRecord>> Machines() => _machines?.All() ?? [];

    /// <summary>Each model's name with the model it means, as this daemon has applied the group's log.</summary>
    public IReadOnlyList<KeyValuePair<string, ModelDeclared>> MachineModels() => _machines?.Models() ?? [];

    /// <summary>
    /// Proposes a move as a compare-and-set, and waits for it to be applied here (Q539): the result says whether it took,
    /// or the machine had moved first, and where the machine is now, as this daemon has applied it.
    /// </summary>
    /// <exception cref="DaemonException">The group couldn't apply it in time, as with no leader, or this daemon left it.</exception>
    public async Task<MachineCommit> MoveMachineAsync(MachineMove move, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(move);
        var applied = await ProposeCommandAsync(RaftMachinesTopic.TopicName, MachineCodec.Move(move), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        var now = _machines?.Read(move.Key);
        return MachineCodec.ReadResult(applied.Result) is { } result
            ? new MachineCommit(result.Outcome, now, result.Why)
            : new MachineCommit(MoveOutcome.Refused, now, "the group's log didn't take the move");
    }

    /// <summary>Says through the group's log which model a model's name means from now on (Q540, Q550).</summary>
    public Task DeclareModelAsync(string model, string hash, string by, CancellationToken cancellationToken) =>
        ProposeCommandAsync(RaftMachinesTopic.TopicName, MachineCodec.Declare(model, hash, by), TimeSpan.FromSeconds(15), cancellationToken);

    // Proposes a command of a topic under this daemon's client ID and the next serial, so a retry isn't applied twice,
    // and waits for it to be applied here.
    private async Task<AppliedEntry> ProposeCommandAsync(string topic, byte[] command, TimeSpan within, CancellationToken cancellationToken)
    {
        var (entry, waiter) = await OnLoopAsync(() =>
        {
            InGroup();
            var serial = ++_serial;
            var acked = _outstanding.Count == 0 ? serial - 1 : _outstanding.Min - 1;
            _outstanding.Add(serial);
            var waiting = new TaskCompletionSource<AppliedEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
            _proposals[serial] = waiting;
            return (Entry.Command(topic, command, new ClientStamp(_client, serial, acked)), waiting);
        }).ConfigureAwait(false);
        return await ProposeUntilAsync(() => _node!.Propose(entry), waiter.Task, within, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The notes, read as of an index the leader confirmed it still leads at (ReadIndex, Q521).</summary>
    public async Task<RaftNotes> NotesAsync(CancellationToken cancellationToken)
    {
        var index = await ReadIndexAsync("a read that must see the latest notes", cancellationToken).ConfigureAwait(false);
        return await OnLoopAsync(() => new RaftNotes(_notes!.Notes, index)).ConfigureAwait(false);
    }

    /// <summary>
    /// Where a machine is, as of an index the leader confirmed it still leads at, so every move committed before this
    /// was asked is seen (<c>Check consistency=leader</c>, Q560).
    /// </summary>
    /// <exception cref="DaemonException">No leader could confirm it in time, or this daemon is in no group.</exception>
    public async Task<MachineRecord?> ReadMachineLatestAsync(MachineKey key, CancellationToken cancellationToken)
    {
        await ReadIndexAsync("a Check that must see the latest moves", cancellationToken).ConfigureAwait(false);
        return _machines?.Read(key);
    }

    // Asks the leader for the index a read must wait for, and waits until it's applied here (ReadIndex, §6.4).
    private async Task<long> ReadIndexAsync(string what, CancellationToken cancellationToken)
    {
        var deadline = _options.Clock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (outcome, waiter) = await OnLoopAsync(() =>
            {
                InGroup();
                var id = ++_readId;
                var waiting = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                _reads[id] = waiting;
                var result = _node!.Read(id);
                if (result.Outcome is ProposeOutcome.NoLeader or ProposeOutcome.Refused)
                    _reads.Remove(id);
                return (result, waiting);
            }).ConfigureAwait(false);
            if (outcome.Outcome is ProposeOutcome.Appended or ProposeOutcome.Forwarded)
            {
                long index;
                try
                {
                    index = await waiter.Task.WaitAsync(Retry, _options.Clock, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    index = -1;
                }
                if (index >= 0)
                {
                    await AppliedThroughAsync(index, cancellationToken).ConfigureAwait(false);
                    return index;
                }
            }
            if (_options.Clock.GetElapsedTime(deadline) > TimeSpan.FromSeconds(15))
                throw new DaemonException(503, $"The group has no leader that can confirm it still leads, so {what} can't be answered.");
            await Task.Delay(TimeSpan.FromMilliseconds(200), _options.Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Forgets a machine of the group, or with no name, every machine of a model, through its log; gives how many (Q561).</summary>
    /// <exception cref="DaemonException">The group couldn't apply it in time, or this daemon is in no group.</exception>
    public async Task<int> ForgetMachinesAsync(string model, string? name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        var applied = await ProposeCommandAsync(RaftMachinesTopic.TopicName, MachineCodec.Forget(model, name), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return MachineCodec.ReadForgotten(applied.Result) ?? 0;
    }

    // ───── Asking the leader to move a machine (Q558) ─────

    /// <summary>
    /// What moves a machine when another member asks this daemon, as its leader, to: set by the daemon's machines, which
    /// know the models this daemon runs.
    /// </summary>
    public Func<MachineAsk, CancellationToken, Task<MachineAnswer>>? MoveFor { get; set; }

    /// <summary>How long a member waits for the leader's answer before it carries on itself.</summary>
    public static readonly TimeSpan AskWithin = TimeSpan.FromSeconds(5);

    private long _movedForOthers;
    private long _asked;

    /// <summary>
    /// Asks the group's leader to move a machine for this daemon, and waits for its answer: null if there's no leader,
    /// or it didn't answer in time. When this daemon leads, it moves the machine itself.
    /// </summary>
    public async Task<MachineAnswer?> AskLeaderAsync(MachineAsk ask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ask);
        var (leader, group) = await OnLoopAsync(() => (_problem is null ? _node?.Leader : null, _group)).ConfigureAwait(false);
        if (leader is null || group is null)
            return null;
        if (leader == _options.DaemonId)
            return MoveFor is { } move ? await move(ask, cancellationToken).ConfigureAwait(false) : null;

        var id = Interlocked.Increment(ref _askId);
        var waiting = new TaskCompletionSource<MachineAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asks[id] = waiting;
        try
        {
            var body = MachineCodec.Ask(ask with { Id = id });
            if (!_peers.Send(leader, () => new MachineFrame(group, body)))
                return null;
            Interlocked.Increment(ref _asked);
            return await waiting.Task.WaitAsync(AskWithin, _options.Clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _asks.TryRemove(id, out _);
        }
    }

    // On a connection's own thread: a member asking this daemon to move a machine, or the leader answering this one.
    private void Asked(MeepLink link, MachineFrame frame)
    {
        var group = _group;
        if (group is null || frame.Group != group)
            return;
        object read;
        try
        {
            read = MachineCodec.ReadAskOrAnswer(frame.Body);
        }
        catch (FormatException exception)
        {
            _work.Writer.TryWrite(() => NoticeOnce($"unreadable-ask:{link.PeerKey}", $"dropped a request from {link.PeerKey} that can't be read: {exception.Message}"));
            return;
        }
        switch (read)
        {
            case MachineAnswer answer:
                if (_asks.TryGetValue(answer.Id, out var waiting))
                    waiting.TrySetResult(answer);
                break;
            case MachineAsk ask:
                var (key, daemon) = (link.PeerKey, link.Daemon);
                _ = Task.Run(() => AnswerAsync(key, daemon, group, ask));
                break;
        }
    }

    // Moves a machine for a member that asked, if this daemon leads, and sends it the answer. Only a member is answered,
    // known by the key its connection proved, as Raft's own messages are (Q513).
    private async Task AnswerAsync(string key, string? daemon, string group, MachineAsk ask)
    {
        bool leads;
        string? asker;
        try
        {
            (leads, asker) = await OnLoopAsync(() =>
            {
                var configuration = _node?.Configuration;
                var member = configuration?.Members.FirstOrDefault(m => m.Key == key)?.Id
                    ?? (daemon is not null && configuration?.Find(daemon) is { Key: null or "" } ? daemon : null);
                return (_node is { Role: RaftRole.Leader } && _problem is null, member);
            }).ConfigureAwait(false);
        }
        catch (DaemonException)
        {
            return; // stopping
        }
        if (asker is null)
            return;
        MachineAnswer answer;
        try
        {
            if (!leads)
                answer = new MachineAnswer(ask.Id, MachineAnswerStatus.NotLeader, null, "this daemon doesn't lead the group");
            else if (MoveFor is not { } move)
                answer = new MachineAnswer(ask.Id, MachineAnswerStatus.UnknownModel, null, "this daemon runs no machines");
            else
            {
                answer = await move(ask, _stopping.Token).ConfigureAwait(false) with { Id = ask.Id };
                if (answer.Status == MachineAnswerStatus.Done)
                    Interlocked.Increment(ref _movedForOthers);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
#pragma warning disable CA1031 // whatever went wrong is the asker's answer
        catch (Exception exception)
#pragma warning restore CA1031
        {
            answer = new MachineAnswer(ask.Id, MachineAnswerStatus.Failed, null, exception.Message);
        }
        var body = MachineCodec.Answer(answer);
        _peers.Send(asker, () => new MachineFrame(group, body));
    }

    /// <summary>
    /// Leaves the group: asks it to remove this daemon, then forgets the group. With <paramref name="force"/>, forgets
    /// it without asking, as for a damaged log (Q528).
    /// </summary>
    public async Task<RaftChange> LeaveAsync(bool force, CancellationToken cancellationToken)
    {
        var steps = new List<string>();
        var (inGroup, alone) = await OnLoopAsync(() => (_node is not null, _applied.Voters.All(v => v.Id == _options.DaemonId))).ConfigureAwait(false);
        if (inGroup && !force && !alone)
        {
            await ChangeAsync(c => c.Without(_options.DaemonId), c => c.Find(_options.DaemonId) is null, cancellationToken).ConfigureAwait(false);
            steps.Add("The group removed this daemon.");
        }
        await OnLoopAsync(() =>
        {
            var group = _group;
            if (group is not null)
                _left.Add(group);
            Close();
            _problem = null;
            if (Directory.Exists(_options.Folder))
                Directory.Delete(_options.Folder, recursive: true);
            steps.Add(group is null ? "Raft's folder was cleared." : $"Forgot group {group}.");
            return 0;
        }).ConfigureAwait(false);
        return new RaftChange(steps, await StatusAsync().ConfigureAwait(false));
    }

    // Proposes a change of members until it's applied here, as the leader may change or a forwarded request be lost.
    private async Task ChangeAsync(Func<Configuration, Configuration> change, Func<Configuration, bool> done, CancellationToken cancellationToken)
    {
        var waiter = await OnLoopAsync(() =>
        {
            InGroup();
            var waiting = new TaskCompletionSource<Configuration>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (done(_applied))
                waiting.TrySetResult(_applied);
            else
                _configurations.Add((done, waiting));
            return waiting;
        }).ConfigureAwait(false);
        await ProposeUntilAsync(() => _node!.ChangeMembers(change(_node.Configuration)), waiter.Task, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForAsync(Func<Configuration, bool> done, TimeSpan within, CancellationToken cancellationToken)
    {
        var waiter = await OnLoopAsync(() =>
        {
            var waiting = new TaskCompletionSource<Configuration>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (done(_applied))
                waiting.TrySetResult(_applied);
            else
                _configurations.Add((done, waiting));
            return waiting;
        }).ConfigureAwait(false);
        try
        {
            await waiter.Task.WaitAsync(within, _options.Clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new DaemonException(504, $"It hadn't caught up after {within.TotalMinutes:0} minutes. It's still a learner, and is made a voter when it catches up; see: meep raft status");
        }
    }

    // Proposes, and again each second, until the waiter completes or time runs out. Refusals that won't change by
    // waiting are given straight back.
    private async Task<T> ProposeUntilAsync<T>(Func<Proposed> propose, Task<T> waiter, TimeSpan within, CancellationToken cancellationToken)
    {
        var started = _options.Clock.GetTimestamp();
        string? last = null;
        while (!waiter.IsCompleted)
        {
            var result = await OnLoopAsync(() => waiter.IsCompleted ? new Proposed(ProposeOutcome.Appended) : propose()).ConfigureAwait(false);
            last = result.Outcome switch
            {
                ProposeOutcome.NoLeader => "the group has no leader",
                ProposeOutcome.Refused => result.Why,
                _ => last,
            };
            try
            {
                return await waiter.WaitAsync(Retry, _options.Clock, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (_options.Clock.GetElapsedTime(started) > within)
                    throw new DaemonException(504, $"The group didn't apply it within {within.TotalSeconds:0} seconds{(last is null ? "" : $": {last}")}.");
            }
        }
        return await waiter.ConfigureAwait(false);
    }

    private async Task AppliedThroughAsync(long index, CancellationToken cancellationToken)
    {
        var waiter = await OnLoopAsync(() =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_state is null || _state.Index >= index)
                done.TrySetResult();
            else
                _applying.Add((index, done));
            return done;
        }).ConfigureAwait(false);
        await waiter.Task.WaitAsync(TimeSpan.FromSeconds(15), _options.Clock, cancellationToken).ConfigureAwait(false);
    }

    private void InGroup()
    {
        if (_problem is not null)
            throw new DaemonException(409, $"Raft isn't running here: {_problem}");
        if (_node is null)
            throw new DaemonException(409, "This daemon isn't in a Raft group. Start one with: meep raft init");
    }

    private RaftStatus Status()
    {
        var status = new RaftStatus(_options.DaemonId, _node is not null) { Problem = _problem, Group = _group };
        if (_node is not { } node)
            return status;
        var now = NowMs;
        var followers = node.Role == RaftRole.Leader ? node.Followers : null;
        var members = node.Configuration.Members.Select(m =>
        {
            var self = m.Id == _options.DaemonId;
            var clock = _clocks.GetValueOrDefault(m.Id);
            var best = clock?.Best(now);
            var phi = clock?.Phi(now);
            var peer = self ? null : _peers.StateOf(m.Id);
            (long Match, long Next, string State, bool Active)? progress = followers is not null && followers.TryGetValue(m.Id, out var p) ? p : null;
            return new RaftMemberStatus(m.Id, Describe(m.Role) + (m.Becomes is { } b ? $" (to be a {Describe(b)})" : ""), m.Address)
            {
                Key = m.Key,
                Self = self,
                Leader = node.Leader == m.Id,
                Match = self && node.Role == RaftRole.Leader ? node.LastIndex : progress?.Match,
                Progress = progress?.State,
                Connected = peer?.Connected,
                Problem = peer is { Connected: false } ? peer.Value.Problem : null,
                OffsetMs = best is { } o ? Math.Round(o.OffsetMs, 1) : null,
                RoundTripMs = best is { } t ? Math.Round(t.TripMs, 1) : null,
                Phi = phi is { } f ? Math.Round(f, 2) : null,
                Suspect = phi > RaftClock.SuspectPhi,
            };
        }).ToList();
        return status with
        {
            State = node.Role switch
            {
                RaftRole.PreCandidate => "pre-candidate",
                var role => role.ToString().ToLowerInvariant(),
            },
            Term = node.Term,
            Leader = node.Leader,
            Commit = node.Committed,
            Applied = node.Applied,
            LastIndex = node.LastIndex,
            SnapshotIndex = node.SnapshotIndex,
            HeartbeatMs = node.Configuration.Timing.HeartbeatMs,
            ElectionMs = node.Configuration.Timing.ElectionMs,
            Members = members,
            Syncs = _disk?.Syncs ?? 0,
            SaveMs = _saves == 0 ? null : Math.Round(_saveTicks * 1000.0 / Stopwatch.Frequency / _saves, 3),
            MovesAsked = Interlocked.Read(ref _asked),
            MovesForOthers = Interlocked.Read(ref _movedForOthers),
        };
    }

    // ───── Helpers ─────

    private RaftClock ClockOf(string id)
    {
        if (!_clocks.TryGetValue(id, out var clock))
            _clocks[id] = clock = new RaftClock();
        return clock;
    }

    private long NowMs => (long)(_options.Clock.GetTimestamp() * 1000.0 / _options.Clock.TimestampFrequency);

    private string? DefaultAddress()
    {
        if (_options.Listen is not { } listen || !Uri.TryCreate(listen, UriKind.Absolute, out var url))
            return null;
        var host = url.Host is "0.0.0.0" or "::" or "[::]" or "*" or "+" ? $"{Environment.MachineName.Split('.')[0].ToLowerInvariant()}.local" : url.Host;
        return $"{MeepAddress.Scheme}://{host}:{url.Port}/{Inbox}";
    }

    private void NoticeOnce(string key, string text)
    {
        if (_noticed.Count < 1000 && _noticed.Add(key))
            _options.Log($"[raft] {text}");
    }

    private static string Describe(MemberRole? role) => role switch
    {
        MemberRole.Voter => "voter",
        MemberRole.Witness => "witness",
        MemberRole.Learner => "learner",
        _ => "a non-member",
    };

    private Task<T> OnLoopAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = _work.Writer.TryWrite(() =>
        {
            try
            {
                done.TrySetResult(work());
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        });
        if (!posted)
            done.TrySetException(new DaemonException(503, "The daemon is stopping."));
        return done.Task;
    }

    public async ValueTask DisposeAsync()
    {
        if (_inbox is not null)
            await _inbox.DisposeAsync().ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        _work.Writer.TryComplete();
        await Task.WhenAll(_loop, _ticker).ConfigureAwait(false);
        await _peers.DisposeAsync().ConfigureAwait(false);
        FailWaiters("the daemon is stopping");
        WaitForSave();
        _disk?.Dispose();
        _stopping.Dispose();
    }
}

using System.Buffers.Binary;
using System.Text;
using Meep2.Raft;

namespace Meep2.Tests.Raft;

/// <summary>What a simulated run does to the group (raft.md, "The simulation").</summary>
internal sealed record SimulationOptions
{
    public int Members { get; init; } = 3;

    /// <summary>Whether one of the first members is a witness.</summary>
    public bool Witness { get; init; }

    /// <summary>How long the faulty part of the run lasts, in virtual milliseconds.</summary>
    public long Duration { get; init; } = 30_000;

    public double Drop { get; init; } = 0.05;

    public double Duplicate { get; init; } = 0.02;

    public int MaxDelayMs { get; init; } = 60;

    /// <summary>How often, on average, something goes wrong: a crash, a partition, a change of members.</summary>
    public int TroubleEveryMs { get; init; } = 1500;

    public bool Crashes { get; init; } = true;

    /// <summary>The longest a disk takes to sync, in milliseconds.</summary>
    public int MaxSyncMs { get; init; } = 5;

    /// <summary>The longest a crashed member stays down, in milliseconds.</summary>
    public int MaxDownMs { get; init; } = 4000;

    public bool Partitions { get; init; } = true;

    public bool MembershipChanges { get; init; } = true;

    public bool Lease { get; init; }

    public int Clients { get; init; } = 3;

    /// <summary>How many clients move state machines by compare-and-set through the <c>change</c> topic (change-check.md).</summary>
    public int Movers { get; init; }

    /// <summary>How many entries a member applies between snapshots.</summary>
    public int SnapshotEvery { get; init; } = 40;

    public int SnapshotChunkBytes { get; init; } = 64;

    /// <summary>
    /// A host that takes input while it saves, and sends a leader's appends before, as <c>RaftHost</c> does; otherwise
    /// input waits for the save.
    /// </summary>
    public bool SavesAside { get; init; }

    /// <summary>A host that sends before it saves, which the checks must catch.</summary>
    public bool SendBeforeSaving { get; init; }

    public bool UnsafeSkipNoOpRule { get; init; }

    public bool PreVote { get; init; } = true;

    public bool CheckQuorum { get; init; } = true;

    /// <summary>Whether the run ends by healing everything and checking a leader commits within a bound.</summary>
    public bool CheckLiveness { get; init; } = true;

    /// <summary>Keeps a trace of the last events, to print with a failure.</summary>
    public bool Trace { get; init; }

    /// <summary>Runs a standby pipeline on the leader, followed by the other voters (standby.md).</summary>
    public bool Standby { get; init; }

    /// <summary>A leader that catches followers up by sequence number alone, ignoring the epoch, which the checks must catch.</summary>
    public bool UnsafeCatchUpBySequence { get; init; }

    /// <summary>Followers that take frames from any term, with no fence, for counting what the fence refuses.</summary>
    public bool UnsafeNoFence { get; init; }

    /// <summary>Runs a merged pipeline on every member, each merging the others' state (merging.md).</summary>
    public bool Merge { get; init; }
}

/// <summary>A safety property broken, with the seed that breaks it.</summary>
internal sealed class SimulationFailure(string message) : Exception(message);

/// <summary>
/// A seeded, deterministic simulation of a Raft group, as FoundationDB and TigerBeetle test theirs: one
/// <see cref="Random"/> drives the network, the disks, the clocks, crashes, partitions, clients and changes of members,
/// and the safety properties are checked after every step. The same seed always gives the same run.
/// </summary>
internal sealed class RaftSimulation
{
    private const int TickMs = 50;

    private readonly SimulationOptions _options;
    private readonly Random _random;
    private readonly PriorityQueue<Action, (long Time, long Seq)> _events = new();
    private readonly Dictionary<string, SimMember> _members = new(StringComparer.Ordinal);
    private readonly List<SimClient> _clients = [];
    private readonly List<SimMover> _movers = [];
    private readonly Checker _checker;
    private readonly Queue<string> _trace = new();
    private readonly HashSet<(string, string)> _cut = [];
    private long _seq;
    private int _nextMember;
    private long _nextValue;
    private long _nextRead;
    private bool _troubleOver;

    public RaftSimulation(int seed, SimulationOptions? options = null)
    {
        Seed = seed;
        _options = options ?? new SimulationOptions();
        _random = new Random(seed);
        _checker = new Checker(this);
        Moves = new MoveChecker();
    }

    /// <summary>The checks on moves of state machines.</summary>
    internal MoveChecker Moves { get; }

    internal IEnumerable<SimMover> Movers => _movers;

    public int Seed { get; }

    public long Now { get; private set; }

    public long Events { get; private set; }

    public int Elections => _checker.Leaders;

    public long Commits => _checker.Committed;

    public int ReadsChecked => _checker.Reads;

    public int WritesAcked => _checker.Acked;

    public int Snapshots { get; private set; }

    /// <summary>How many of <see cref="Snapshots"/> were taken while the node held entries not yet saved.</summary>
    public int SnapshotsWhileWritten { get; private set; }

    public long LeaseReads => _members.Values.Sum(m => m.LeaseReads);

    public int WitnessLeaders => _checker.WitnessLeaders;

    public int ConfigurationsCommitted => _checker.ConfigurationsCommitted;

    public int SnapshotsInstalled { get; private set; }

    /// <summary>The standby pipeline, when <see cref="SimulationOptions.Standby"/>.</summary>
    internal SimStandby? Standby { get; private set; }

    /// <summary>The merged pipeline, when <see cref="SimulationOptions.Merge"/>.</summary>
    internal SimMerge? Merge { get; private set; }

    /// <summary>Runs, throwing <see cref="SimulationFailure"/> naming the seed if a property breaks.</summary>
    public RaftSimulation Run()
    {
        try
        {
            Start();
            RunUntil(_options.Duration);
            if (_options.CheckLiveness)
                CheckLiveness();
            if (Standby is not null && _options.CheckLiveness)
                Standby.CheckConverged();
            if (Merge is not null && _options.CheckLiveness)
                Merge.CheckConverged();
            return this;
        }
        catch (SimulationFailure failure)
        {
            throw new SimulationFailure($"seed {Seed} at {Now} ms: {failure.Message}{TraceText()}");
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException or KeyNotFoundException or NullReferenceException)
        {
            throw new SimulationFailure($"seed {Seed} at {Now} ms: {exception}{TraceText()}");
        }
    }

    private string TraceText() => _options.Trace ? "\n" + string.Join("\n", _trace) : "";

    internal void Note(string text)
    {
        if (!_options.Trace)
            return;
        _trace.Enqueue($"{Now,7} {text}");
        while (_trace.Count > 400)
            _trace.Dequeue();
    }

    // ───── Setting up ─────

    private void Start()
    {
        var ids = Enumerable.Range(0, _options.Members).Select(_ => NewId()).ToList();
        var configuration = new Configuration(ids.Select((id, i) => new Member(id, _options.Witness && i == ids.Count - 1 ? MemberRole.Witness : MemberRole.Voter)),
            new GroupTiming(200, 1000, _options.Lease));
        foreach (var id in ids)
            AddMachine(id, configuration);
        for (var i = 0; i < _options.Clients; i++)
        {
            var client = new SimClient(this, Guid(_random));
            _clients.Add(client);
            At(_random.Next(500, 1500), client.Act);
        }
        for (var i = 0; i < _options.Movers; i++)
        {
            var mover = new SimMover(this, Guid(_random));
            _movers.Add(mover);
            At(_random.Next(500, 1500), mover.Act);
        }
        if (_options.Standby)
        {
            Standby = new SimStandby(this);
            At(_random.Next(100), Standby.Tick);
        }
        if (_options.Merge)
        {
            Merge = new SimMerge(this);
            At(_random.Next(100), Merge.Tick);
        }
        if (_options.Crashes || _options.Partitions || _options.MembershipChanges)
            At(_random.Next(_options.TroubleEveryMs), Trouble);
    }

    private string NewId() => $"n{++_nextMember}";

    private SimMember AddMachine(string id, Configuration configuration)
    {
        var member = new SimMember(this, id, configuration, _random.NextDouble() * 0.02 - 0.01);
        _members[id] = member;
        member.Boot();
        return member;
    }

    internal static Guid Guid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }

    internal RaftOptions OptionsFor(string id) => new()
    {
        Id = id,
        Random = new Random(_random.Next()),
        TickMs = TickMs,
        PreVote = _options.PreVote,
        CheckQuorum = _options.CheckQuorum,
        SnapshotChunkBytes = _options.SnapshotChunkBytes,
        MaxAppendBytes = 512,
        Window = 8,
        UnsafeSkipNoOpRule = _options.UnsafeSkipNoOpRule,
    };

    internal SimulationOptions Options => _options;

    internal Random Random => _random;

    internal Checker Checker => _checker;

    internal int TickInterval => TickMs;

    internal IEnumerable<SimMember> Machines => _members.Values;

    internal SimMember? Machine(string id) => _members.GetValueOrDefault(id);

    // ───── Time ─────

    internal void At(long delay, Action action) => _events.Enqueue(action, (Now + Math.Max(0, delay), ++_seq));

    /// <summary>Runs on for <paramref name="ms"/>.</summary>
    internal void RunFor(long ms) => RunUntil(Now + ms);

    /// <summary>Whether the network between two members is cut.</summary>
    internal bool Cut(string from, string to) => _cut.Contains((from, to));

    /// <summary>Whether the trouble is over, and the network no longer drops anything.</summary>
    internal bool TroubleOver => _troubleOver;

    private void RunUntil(long end)
    {
        while (_events.TryPeek(out _, out var when) && when.Time <= end)
        {
            var action = _events.Dequeue();
            Now = when.Time;
            Events++;
            action();
            _checker.AfterStep();
        }
        Now = Math.Max(Now, end);
    }

    // ───── The network ─────

    internal void Send(RaftMessage message)
    {
        if (!_members.TryGetValue(message.To, out var to))
            return;
        if (_cut.Contains((message.From, message.To)))
            return;
        if (!_troubleOver && _random.NextDouble() < _options.Drop)
            return;
        var copies = !_troubleOver && _random.NextDouble() < _options.Duplicate ? 2 : 1;
        for (var i = 0; i < copies; i++)
        {
            var delay = 1 + _random.Next(_options.MaxDelayMs);
            if (!_troubleOver && _random.NextDouble() < 0.01)
                delay += _random.Next(1500); // now and then, a long way round
            At(delay, () => to.Deliver(message));
        }
    }

    // ───── Trouble ─────

    private void Trouble()
    {
        if (_troubleOver)
            return;
        var roll = _random.Next(100);
        if (roll < 30 && _options.Crashes)
            Crash();
        else if (roll < 55 && _options.Partitions)
            Partition();
        else if (roll < 75 && _options.MembershipChanges)
            ChangeMembers();
        else if (roll < 85)
            TransferLeadership();
        At(_random.Next(_options.TroubleEveryMs * 2), Trouble);
    }

    private void Crash()
    {
        var up = _members.Values.Where(m => m.IsUp).ToList();
        if (up.Count == 0)
            return;
        var member = up[_random.Next(up.Count)];
        member.Crash();
        At(_random.Next(10, _options.MaxDownMs), member.Boot);
    }

    private void Partition()
    {
        var ids = _members.Keys.ToList();
        var kind = _random.Next(3);
        var cut = new List<(string, string)>();
        if (kind == 0)
        {
            // One member cut off.
            var lone = ids[_random.Next(ids.Count)];
            foreach (var other in ids.Where(i => i != lone))
            {
                cut.Add((lone, other));
                cut.Add((other, lone));
            }
        }
        else if (kind == 1)
        {
            // Two sides.
            var shuffled = ids.OrderBy(_ => _random.Next()).ToList();
            var side = shuffled.Take(_random.Next(1, Math.Max(2, shuffled.Count))).ToHashSet();
            foreach (var a in ids)
            {
                foreach (var b in ids)
                {
                    if (side.Contains(a) != side.Contains(b))
                        cut.Add((a, b));
                }
            }
        }
        else
        {
            // One way only: a can't reach b.
            var a = ids[_random.Next(ids.Count)];
            var b = ids[_random.Next(ids.Count)];
            if (a != b)
                cut.Add((a, b));
        }
        foreach (var pair in cut)
            _cut.Add(pair);
        Note($"partition {string.Join(" ", cut.Select(c => $"{c.Item1}-x>{c.Item2}"))}");
        At(_random.Next(200, 6000), () =>
        {
            foreach (var pair in cut)
                _cut.Remove(pair);
            Note("partition healed");
        });
    }

    private void ChangeMembers()
    {
        var leader = _members.Values.FirstOrDefault(m => m.Node is { Role: RaftRole.Leader });
        if (leader?.Node is not { } node)
            return;
        var configuration = node.Configuration;
        var voters = configuration.Voters.Count();
        var learner = configuration.Members.FirstOrDefault(m => m.Role == MemberRole.Learner);
        Configuration next;
        if (learner is not null)
        {
            // Promote the learner once it has caught up, or give up on it.
            var progress = node.Followers.GetValueOrDefault(learner.Id);
            next = progress.Match >= node.Committed - 3 || _random.Next(4) == 0
                ? configuration.With(learner with { Role = _random.Next(5) == 0 && !configuration.Members.Any(m => m.Role == MemberRole.Witness) ? MemberRole.Witness : MemberRole.Voter })
                : configuration.Without(learner.Id);
        }
        else if (voters < 5 && (voters <= 3 || _random.Next(2) == 0))
        {
            var id = NewId();
            AddMachine(id, Configuration.Empty);
            next = configuration.With(new Member(id, MemberRole.Learner));
        }
        else
        {
            var members = configuration.Members.ToList();
            next = configuration.Without(members[_random.Next(members.Count)].Id);
        }
        var proposed = node.ChangeMembers(next);
        Note($"{leader.Id} change members to {next}: {proposed.Outcome} {proposed.Why}");
        leader.AfterInput();
    }

    private void TransferLeadership()
    {
        var leader = _members.Values.FirstOrDefault(m => m.Node is { Role: RaftRole.Leader });
        if (leader?.Node is not { } node)
            return;
        var voters = node.Configuration.Members.Where(m => m.Role == MemberRole.Voter && m.Id != leader.Id).ToList();
        if (voters.Count == 0)
            return;
        var target = voters[_random.Next(voters.Count)].Id;
        Note($"{leader.Id} transfer to {target}: {node.TransferTo(target).Outcome}");
        leader.AfterInput();
    }

    // ───── The end: heal, and check a leader commits ─────

    private void CheckLiveness()
    {
        _troubleOver = true;
        _cut.Clear();
        foreach (var member in _members.Values.Where(m => !m.IsUp))
            member.Boot();
        var deadline = Now + 30_000;
        var marker = ++_nextValue;
        long? proposedAt = null;
        var why = "no leader committed";
        while (Now < deadline)
        {
            RunUntil(Now + 250);
            if (_checker.ValueCommitted(marker))
            {
                // A majority committing isn't enough: every up member of the leader's committed configuration must
                // know the leader, or one can be left out of the group for good while the rest carry on.
                if (Unaware() is not { } unaware)
                    return;
                why = $"members that don't know the leader: {unaware}";
                continue;
            }
            if (proposedAt is { } at && Now - at < 3000)
                continue;
            var leader = _members.Values.FirstOrDefault(m => m.Node is { Role: RaftRole.Leader, CommittedInTerm: true });
            if (leader is not null)
            {
                leader.Do(() => leader.Node!.Propose(Entry.Command("reg", Value(marker))));
                proposedAt = Now;
            }
        }
        var states = string.Join("; ", _members.Values.Select(m => m.Describe()));
        throw new SimulationFailure($"{why} within 30 s of healing: {states}");
    }

    /// <summary>The up members of the leader's committed configuration that don't know it as their leader, or null.</summary>
    private string? Unaware()
    {
        var leaders = _members.Values.Where(m => m.Node is { Role: RaftRole.Leader, CommittedInTerm: true }).ToList();
        if (leaders.Count != 1)
            return $"{leaders.Count} leaders";
        var node = leaders[0].Node!;
        var unaware = SimMember.ConfigurationAt(node, node.Committed).Members
            .Where(m => m.Id != node.Id && Machine(m.Id) is { IsUp: true, Node: { } other } && other.Leader != node.Id)
            .Select(m => m.Id)
            .ToList();
        return unaware.Count == 0 ? null : string.Join(", ", unaware);
    }

    internal long NewValue() => ++_nextValue;

    internal long NewReadId() => ++_nextRead;

    internal static byte[] Value(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    internal void Snapshotted(bool written)
    {
        Snapshots++;
        if (written)
            SnapshotsWhileWritten++;
    }

    internal void Installed() => SnapshotsInstalled++;

    internal IEnumerable<SimClient> Clients => _clients;
}

/// <summary>A simulated register: every value applied, folded into a hash, and counted.</summary>
internal sealed class SimRegister : IRaftTopic
{
    public string Name => "reg";

    public ulong Hash { get; private set; } = 14695981039346656037UL;

    public long Count { get; private set; }

    public HashSet<long> Values { get; } = [];

    public ReadOnlyMemory<byte> Apply(Entry entry)
    {
        foreach (var b in entry.Data.Span)
            Hash = (Hash ^ b) * 1099511628211UL;
        Count++;
        if (entry.Data.Length == 8)
            Values.Add(BinaryPrimitives.ReadInt64BigEndian(entry.Data.Span));
        return RaftSimulation.Value(Count);
    }

    public byte[] Save()
    {
        var bytes = new byte[16 + 8 * Values.Count];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, Hash);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(8), Count);
        var at = 16;
        foreach (var value in Values.Order())
        {
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(at), value);
            at += 8;
        }
        return bytes;
    }

    public void Restore(ReadOnlySpan<byte> bytes)
    {
        Values.Clear();
        if (bytes.Length < 16)
        {
            Hash = 14695981039346656037UL;
            Count = 0;
            return;
        }
        Hash = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        Count = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        for (var at = 16; at + 8 <= bytes.Length; at += 8)
            Values.Add(BinaryPrimitives.ReadInt64BigEndian(bytes[at..]));
    }
}

/// <summary>
/// A simulated disk: what's synced survives a crash; what's written and not yet synced may survive in part, or not at
/// all, as on a real disk.
/// </summary>
internal sealed class SimDisk
{
    public HardState Hard { get; private set; }

    public Snapshot Snapshot { get; private set; }

    public List<Entry> Log { get; } = [];

    private readonly List<Action> _unsynced = [];

    public SimDisk(Configuration configuration) => Snapshot = RaftStart.New(configuration).Snapshot;

    public RaftStart Start() => new(Hard, Snapshot, [.. Log]);

    /// <summary>Writes what a Ready asks, unsynced: each block a step that a crash may cut short.</summary>
    public void Write(Ready ready)
    {
        if (ready.Snapshot is { } snapshot)
        {
            _unsynced.Add(() =>
            {
                // A snapshot from the leader replaces the whole log: what followed it here was another history.
                Snapshot = snapshot;
                Log.Clear();
            });
        }
        if (ready.Entries.Count > 0)
        {
            var entries = ready.Entries;
            _unsynced.Add(() =>
            {
                var first = entries[0].Index;
                Log.RemoveAll(e => e.Index >= first);
                Log.AddRange(entries);
            });
        }
        if (ready.HardState is { } hard)
            _unsynced.Add(() => Hard = hard);
    }

    public void Sync()
    {
        foreach (var write in _unsynced)
            write();
        _unsynced.Clear();
    }

    /// <summary>A crash: some first part of what wasn't synced reached the disk, perhaps none of it.</summary>
    public void Crash(Random random)
    {
        var kept = random.Next(_unsynced.Count + 1);
        for (var i = 0; i < kept; i++)
            _unsynced[i]();
        _unsynced.Clear();
    }

    /// <summary>A snapshot the host wrote itself, with the entries after it, whole and synced, as StateFile.WriteWhole does.</summary>
    public void Compact(Snapshot snapshot, IReadOnlyList<Entry> after)
    {
        Sync();
        Snapshot = snapshot;
        Log.Clear();
        Log.AddRange(after);
    }
}

/// <summary>A simulated daemon: its node, its disk, its state machine, and a host that handles each Ready in order.</summary>
internal sealed class SimMember(RaftSimulation sim, string id, Configuration configuration, double drift)
{
    private readonly SimDisk _disk = new(configuration);
    private readonly Queue<Action> _waiting = new();
    private readonly List<(long RequestId, long Index, SimClient Client)> _reads = [];
    private int _incarnation;
    private bool _busy;
    private ReplicatedState _state = null!;
    private SimRegister _register = null!;
    private Meep2.Daemon.Raft.RaftMachinesTopic _change = null!;

    public string Id => id;

    public RaftNode? Node { get; private set; }

    public bool IsUp => Node is not null;

    public ReplicatedState State => _state;

    public SimRegister Register => _register;

    /// <summary>Its machines, as it has applied the log.</summary>
    public Meep2.Daemon.Raft.RaftMachinesTopic Change => _change;

    public void Boot()
    {
        if (IsUp)
            return;
        _incarnation++;
        _register = new SimRegister();
        _change = new Meep2.Daemon.Raft.RaftMachinesTopic();
        _state = new ReplicatedState([_register, _change]);
        var start = _disk.Start();
        _state.Restore(start.Snapshot);
        Node = new RaftNode(sim.OptionsFor(id), start);
        sim.Checker.Started(this);
        sim.Standby?.Booted(id);
        sim.Note($"{id} boots at {start.HardState} snapshot {start.Snapshot.Meta.Index}@{start.Snapshot.Meta.Term} log {start.Entries.Count} [{start.Snapshot.Meta.Configuration}]");
        var incarnation = _incarnation;
        sim.At(sim.Random.Next(sim.TickInterval), () => TickLoop(incarnation));
        AfterInput();
    }

    public long LeaseReads => _leaseReadsBefore + (Node?.LeaseReads ?? 0);

    private long _leaseReadsBefore;

    public void Crash()
    {
        if (!IsUp)
            return;
        _leaseReadsBefore += Node!.LeaseReads;
        sim.Note($"{id} crashes");
        Node = null;
        sim.Standby?.Crashed(id);
        _incarnation++;
        _busy = false;
        _waiting.Clear();
        foreach (var read in _reads)
            read.Client.ReadFailed(read.RequestId);
        _reads.Clear();
        _disk.Crash(sim.Random);
    }

    private void TickLoop(int incarnation)
    {
        if (incarnation != _incarnation)
            return;
        Do(() => Node!.Tick());
        sim.At((long)Math.Round(sim.TickInterval * (1 + drift)), () => TickLoop(incarnation));
    }

    public void Deliver(RaftMessage message)
    {
        if (!IsUp)
            return;
        Do(() =>
        {
            sim.Note($"deliver {message}");
            Node!.Step(message);
        });
    }

    // Runs input to the node now, or once the host has finished saving, unless it saves aside.
    public void Do(Action input)
    {
        if (!IsUp)
            return;
        if (_busy)
        {
            if (sim.Options.SavesAside)
                input(); // it's in the next save
            else
                _waiting.Enqueue(input);
            return;
        }
        input();
        AfterInput();
    }

    public void AfterInput()
    {
        while (IsUp && !_busy && Node!.HasReady)
        {
            var ready = Node.TakeReady();
            sim.Checker.Saving(this, ready);
            _disk.Write(ready);
            var after = ready.Messages;
            if (sim.Options.SendBeforeSaving)
            {
                SendAll(after);
                after = [];
            }
            else if (sim.Options.SavesAside && Node.Role == RaftRole.Leader)
            {
                var early = ready.Messages.ToLookup(m => m.Term == _disk.Hard.Term && m.Kind is MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot);
                SendAll(early[true]);
                after = [.. early[false]];
            }
            if (ready.MustSync)
            {
                _busy = true;
                var incarnation = _incarnation;
                sim.At(sim.Random.Next(1, sim.Options.MaxSyncMs + 1), () =>
                {
                    if (incarnation != _incarnation)
                        return;
                    _disk.Sync();
                    Finish(ready, after);
                    _busy = false;
                    while (IsUp && !_busy && _waiting.Count > 0)
                    {
                        _waiting.Dequeue()();
                        AfterInput();
                    }
                    AfterInput();
                });
                return;
            }
            _disk.Sync(); // a commit index alone, written without a sync
            Finish(ready, after);
        }
    }

    private void SendAll(IEnumerable<RaftMessage> messages)
    {
        foreach (var message in messages)
            sim.Send(message);
    }

    private void Finish(Ready ready, IReadOnlyList<RaftMessage> messages)
    {
        SendAll(messages);
        if (ready.Snapshot is { } snapshot)
        {
            _state.Restore(snapshot);
            sim.Installed();
            sim.Checker.Restored(this, snapshot);
        }
        foreach (var entry in ready.Committed)
        {
            var applied = _state.Apply(entry);
            sim.Checker.Applied(this, applied);
            if (entry.Topic == Meep2.Daemon.Raft.RaftMachinesTopic.TopicName)
            {
                sim.Moves.Applied(this, applied);
                foreach (var mover in sim.Movers)
                    mover.Applied(this, applied);
            }
            else if (entry.Client is { } stamp)
            {
                foreach (var client in sim.Clients)
                    client.Applied(this, stamp, entry.Index);
            }
        }
        foreach (var read in ready.Reads)
        {
            var client = sim.Clients.FirstOrDefault(c => c.Owns(read.RequestId));
            if (client is null)
                continue;
            if (read.Failed)
                client.ReadFailed(read.RequestId);
            else
                _reads.Add((read.RequestId, read.Index, client));
        }
        Node!.Advance();
        AnswerReads();
        MaybeCompact();
    }

    private void AnswerReads()
    {
        for (var i = _reads.Count - 1; i >= 0; i--)
        {
            var (requestId, index, client) = _reads[i];
            if (_state.Index >= index)
            {
                _reads.RemoveAt(i);
                client.ReadDone(this, requestId, _state.Index);
            }
        }
    }

    private void MaybeCompact()
    {
        var node = Node!;
        if (node.Applied - node.SnapshotIndex < sim.Options.SnapshotEvery || _state.Index != node.Applied)
            return;
        var data = _state.Save();
        var meta = new SnapshotMeta(node.Applied, node.TermAt(node.Applied)!.Value, ConfigurationAt(node, node.Applied));
        _disk.Compact(new Snapshot(meta, data), node.Entries(node.Applied + 1, node.Saved));
        node.Compact(node.Applied, data);
        sim.Snapshotted(written: node.Saved < node.LastIndex);
    }

    internal static Configuration ConfigurationAt(RaftNode node, long index)
    {
        foreach (var entry in node.Entries(node.FirstIndex, index).Reverse())
        {
            if (entry.Kind == EntryKind.Configuration)
                return entry.Configuration!;
        }
        return node.Snapshot.Meta.Configuration;
    }

    public string Describe() => Node is { } node
        ? $"{id} {node.Role} t{node.Term} leader {node.Leader} last {node.LastIndex} commit {node.Committed} [{node.Configuration}]"
        : $"{id} down";
}

/// <summary>A simulated client: proposes values with an ID and serials, retrying until they're applied, and reads.</summary>
internal sealed class SimClient(RaftSimulation sim, Guid id)
{
    private long _serial;
    private long _acked;
    private Pending? _pending;
    private long _attempt;

    private sealed record Pending(bool Read, long Serial, long Value, long RequestId, long StartedAt, long AckedBefore, string Via);

    public bool Owns(long requestId) => _pending is { Read: true } p && p.RequestId == requestId;

    public void Act()
    {
        if (_pending is not null)
            return;
        var read = sim.Random.Next(10) < 3;
        if (read)
            _pending = new Pending(true, 0, 0, sim.NewReadId(), sim.Now, sim.Checker.MaxAcked, "");
        else
            _pending = new Pending(false, ++_serial, sim.NewValue(), 0, sim.Now, 0, "");
        Try();
    }

    private void Try()
    {
        if (_pending is not { } pending)
            return;
        var attempt = ++_attempt;
        var up = sim.Machines.Where(m => m.IsUp && m.Node!.Configuration.Contains(m.Id)).ToList();
        if (up.Count == 0)
        {
            sim.At(200, Try);
            return;
        }
        // Mostly through whoever seems to lead; sometimes anyone.
        var leader = up.FirstOrDefault(m => m.Node!.Role == RaftRole.Leader);
        var via = leader is not null && sim.Random.Next(4) != 0 ? leader : up[sim.Random.Next(up.Count)];
        _pending = pending with { Via = via.Id };
        if (pending.Read)
        {
            var requestId = sim.NewReadId();
            _pending = _pending with { RequestId = requestId };
            via.Do(() =>
            {
                var outcome = via.Node!.Read(requestId);
                if (outcome.Outcome == ProposeOutcome.NoLeader)
                    sim.At(100, () => Retry(attempt));
            });
        }
        else
        {
            var stamp = new ClientStamp(id, pending.Serial, _acked);
            via.Do(() =>
            {
                var outcome = via.Node!.Propose(Entry.Command("reg", RaftSimulation.Value(pending.Value), stamp));
                sim.Note($"client {id.ToString()[..4]} propose {pending.Value} serial {pending.Serial} via {via.Id}: {outcome.Outcome} {outcome.Index}");
            });
        }
        sim.At(1000, () => Retry(attempt));
    }

    private void Retry(long attempt)
    {
        if (attempt == _attempt && _pending is not null)
            Try();
    }

    public void Applied(SimMember member, ClientStamp stamp, long index)
    {
        if (stamp.Client != id || _pending is not { Read: false } pending || stamp.Serial != pending.Serial || member.Id != pending.Via)
            return;
        sim.Checker.WriteAcked(stamp, index);
        _acked = Math.Max(_acked, stamp.Serial);
        _pending = null;
        _attempt++;
        sim.At(sim.Random.Next(20, 400), Act);
    }

    public void ReadDone(SimMember member, long requestId, long appliedIndex)
    {
        if (_pending is not { Read: true } pending || pending.RequestId != requestId)
            return;
        sim.Checker.ReadDone(member, pending.AckedBefore, appliedIndex, pending.StartedAt);
        _pending = null;
        _attempt++;
        sim.At(sim.Random.Next(20, 400), Act);
    }

    public void ReadFailed(long requestId)
    {
        if (_pending is { Read: true } pending && pending.RequestId == requestId)
        {
            var attempt = _attempt;
            sim.At(50, () => Retry(attempt));
        }
    }
}

/// <summary>The safety properties, checked after every step (raft.md, "The simulation").</summary>
internal sealed class Checker(RaftSimulation sim)
{
    private readonly Dictionary<long, string> _leaderOfTerm = [];
    private readonly Dictionary<(long Index, long Term), (string Fingerprint, long? PrevTerm)> _entries = [];
    private readonly Dictionary<long, (long Term, string Fingerprint)> _committed = [];
    private readonly Dictionary<(Guid, long), long> _firstApplied = [];
    private readonly Dictionary<string, long> _lastApplied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (RaftRole Role, long Term)> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<long> _committedValues = [];

    public int Leaders { get; private set; }

    public int WitnessLeaders { get; private set; }

    public int ConfigurationsCommitted { get; private set; }

    public int Transfers { get; private set; }

    public long Committed => _committed.Count;

    public int Reads { get; private set; }

    public int Acked { get; private set; }

    /// <summary>The highest index of a write acknowledged to its client so far.</summary>
    public long MaxAcked { get; private set; }

    public bool IsCommitted(long index) => _committed.ContainsKey(index);

    public bool ValueCommitted(long value) => _committedValues.Contains(value);

    public void Started(SimMember member) => _lastApplied[member.Id] = member.State.Index;

    public void AfterStep()
    {
        foreach (var member in sim.Machines)
        {
            if (member.Node is not { } node)
                continue;
            var was = _seen.GetValueOrDefault(member.Id);
            if (node.Role == RaftRole.Leader && (was.Role != RaftRole.Leader || was.Term != node.Term))
                BecameLeader(member, node);
            _seen[member.Id] = (node.Role, node.Term);
        }
    }

    // Election safety, and leader completeness.
    private void BecameLeader(SimMember member, RaftNode node)
    {
        Leaders++;
        if (node.Configuration.Find(member.Id) is { Role: MemberRole.Witness })
            WitnessLeaders++;
        sim.Note($"{member.Id} leads term {node.Term}");
        if (_leaderOfTerm.TryGetValue(node.Term, out var other) && other != member.Id)
            throw new SimulationFailure($"election safety: {member.Id} and {other} both lead term {node.Term}");
        _leaderOfTerm[node.Term] = member.Id;
        foreach (var (index, (term, _)) in _committed)
        {
            if (index <= node.SnapshotIndex)
                continue;
            if (node.TermAt(index) != term)
                throw new SimulationFailure($"leader completeness: {member.Id} leads term {node.Term} without committed entry {index}@{term} (it has {node.TermAt(index)?.ToString() ?? "nothing"} there)");
        }
    }

    // Log matching: the same index and term always hold the same entry, after the same term.
    public void Saving(SimMember member, Ready ready)
    {
        var node = member.Node!;
        foreach (var entry in ready.Entries)
        {
            var fingerprint = Fingerprint(entry);
            var prev = node.TermAt(entry.Index - 1);
            if (_entries.TryGetValue((entry.Index, entry.Term), out var known))
            {
                if (known.Fingerprint != fingerprint)
                    throw new SimulationFailure($"log matching: {member.Id} has {entry} where another has {known.Fingerprint}");
                if (known.PrevTerm is { } p && prev is { } q && p != q)
                    throw new SimulationFailure($"log matching: {member.Id} has {entry} after term {q}, another after term {p}");
            }
            else
            {
                _entries[(entry.Index, entry.Term)] = (fingerprint, prev);
            }
        }
    }

    // State machine safety: one entry for each index, applied in order without gaps.
    public void Applied(SimMember member, AppliedEntry applied)
    {
        var entry = applied.Entry;
        var last = _lastApplied.GetValueOrDefault(member.Id);
        if (entry.Index != last + 1)
            throw new SimulationFailure($"{member.Id} applied {entry.Index} after {last}");
        _lastApplied[member.Id] = entry.Index;
        var fingerprint = Fingerprint(entry);
        if (_committed.TryGetValue(entry.Index, out var known))
        {
            if (known.Term != entry.Term || known.Fingerprint != fingerprint)
                throw new SimulationFailure($"state machine safety: {member.Id} applied {entry} where another applied {known.Fingerprint}@{known.Term}");
        }
        else
        {
            _committed[entry.Index] = (entry.Term, fingerprint);
            if (entry.Kind == EntryKind.Configuration)
                ConfigurationsCommitted++;
            if (entry.Kind == EntryKind.Command && entry.Data.Length == 8)
                _committedValues.Add(BinaryPrimitives.ReadInt64BigEndian(entry.Data.Span));
        }
        if (entry.Client is { } stamp && applied.Check == SessionCheck.New)
        {
            if (_firstApplied.TryGetValue((stamp.Client, stamp.Serial), out var first) && first != entry.Index)
                throw new SimulationFailure($"a retry applied twice: client {stamp.Client} serial {stamp.Serial} at {first} and {entry.Index}");
            _firstApplied[(stamp.Client, stamp.Serial)] = entry.Index;
        }
    }

    public void Restored(SimMember member, Snapshot snapshot)
    {
        if (_committed.TryGetValue(snapshot.Meta.Index, out var known) && known.Term != snapshot.Meta.Term)
            throw new SimulationFailure($"{member.Id} restored a snapshot at {snapshot.Meta.Index}@{snapshot.Meta.Term}, where {known.Term} was committed");
        _lastApplied[member.Id] = snapshot.Meta.Index;
    }

    public void WriteAcked(ClientStamp stamp, long index)
    {
        Acked++;
        // The index it was first applied at, which every member agrees on.
        var first = _firstApplied.GetValueOrDefault((stamp.Client, stamp.Serial), index);
        MaxAcked = Math.Max(MaxAcked, first);
    }

    // A read sees every write acknowledged before it started.
    public void ReadDone(SimMember member, long ackedBefore, long appliedIndex, long startedAt)
    {
        Reads++;
        if (appliedIndex < ackedBefore)
            throw new SimulationFailure($"a stale read: started at {startedAt} ms, after a write at index {ackedBefore} was acknowledged, it saw only through {appliedIndex}, at {member.Id}");
    }

    private static string Fingerprint(Entry entry) => entry.Kind switch
    {
        EntryKind.Configuration => $"members {entry.Configuration}",
        EntryKind.NoOp => "no-op",
        _ => $"{entry.Topic} {Convert.ToHexString(entry.Data.Span)} {entry.Client}",
    };
}

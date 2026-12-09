using Meep2.Raft;

namespace Meep2.Tests.Raft;

/// <summary>
/// A group of nodes whose messages a test delivers by hand: which, when, and whether at all. Each node's disk is a copy
/// of what it saved, so a crash restarts it from that. No randomness but each node's election timeout, seeded.
/// </summary>
internal sealed class ScriptedGroup
{
    private readonly Dictionary<string, Disk> _disks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RaftNode> _nodes = new(StringComparer.Ordinal);
    private readonly Func<string, RaftOptions> _options;

    public ScriptedGroup(Configuration configuration, Func<string, RaftOptions>? options = null, IEnumerable<string>? others = null)
    {
        _options = options ?? (id => new RaftOptions { Id = id, Random = new Random(id.GetHashCode(StringComparison.Ordinal) & 0xFFFF), TickMs = 50 });
        foreach (var member in configuration.Members)
            Add(member.Id, configuration);
        foreach (var id in others ?? [])
            Add(id, Configuration.Empty);
    }

    /// <summary>Messages sent and not yet delivered or dropped, in the order they were sent.</summary>
    public List<RaftMessage> InFlight { get; } = [];

    /// <summary>Each node's applied entries, in order.</summary>
    public Dictionary<string, List<AppliedEntry>> Applied { get; } = new(StringComparer.Ordinal);

    /// <summary>Each node's read answers.</summary>
    public Dictionary<string, List<ReadState>> Reads { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, ReplicatedState> States { get; } = new(StringComparer.Ordinal);

    public RaftNode this[string id] => _nodes[id];

    public IEnumerable<string> Ids => _nodes.Keys;

    public void Add(string id, Configuration configuration)
    {
        _disks[id] = new Disk { Snapshot = RaftStart.New(configuration).Snapshot };
        Start(id);
    }

    private void Start(string id)
    {
        var disk = _disks[id];
        var state = new ReplicatedState([new Counter()]);
        state.Restore(disk.Snapshot);
        States[id] = state;
        Applied[id] = [];
        Reads[id] = [];
        _nodes[id] = new RaftNode(_options(id), new RaftStart(disk.Hard, disk.Snapshot, [.. disk.Entries]));
    }

    /// <summary>Restarts a node from what it saved; messages to and from it in flight are kept.</summary>
    public void Restart(string id)
    {
        Start(id);
        Pump(id);
    }

    /// <summary>Handles every node's Ready, as a host would: save, send (to <see cref="InFlight"/>), apply, advance.</summary>
    public void Pump()
    {
        foreach (var id in _nodes.Keys.ToList())
            Pump(id);
    }

    public void Pump(string id)
    {
        var node = _nodes[id];
        var disk = _disks[id];
        while (node.HasReady)
        {
            var ready = node.TakeReady();
            if (ready.Snapshot is { } snapshot)
            {
                disk.Snapshot = snapshot;
                disk.Entries.Clear();
                States[id].Restore(snapshot);
            }
            if (ready.Entries.Count > 0)
            {
                disk.Entries.RemoveAll(e => e.Index >= ready.Entries[0].Index);
                disk.Entries.AddRange(ready.Entries);
            }
            if (ready.HardState is { } hard)
                disk.Hard = hard;
            InFlight.AddRange(ready.Messages);
            foreach (var entry in ready.Committed)
                Applied[id].Add(States[id].Apply(entry));
            Reads[id].AddRange(ready.Reads);
            node.Advance();
        }
    }

    /// <summary>Takes the node's state machine snapshot at what it has applied, and compacts its log, as a host does.</summary>
    public void Compact(string id)
    {
        var node = _nodes[id];
        var data = States[id].Save();
        node.Compact(node.Applied, data);
        _disks[id].Snapshot = node.Snapshot;
        _disks[id].Entries.RemoveAll(e => e.Index <= node.Applied);
    }

    /// <summary>Delivers the messages in flight that match, once each, then pumps; says how many went.</summary>
    public int Deliver(Func<RaftMessage, bool>? which = null)
    {
        var going = InFlight.Where(which ?? (_ => true)).ToList();
        foreach (var message in going)
            InFlight.Remove(message);
        foreach (var message in going)
        {
            if (_nodes.TryGetValue(message.To, out var node))
                node.Step(message);
        }
        Pump();
        return going.Count;
    }

    /// <summary>Delivers until nothing more is in flight that matches, or the rounds run out.</summary>
    public void Settle(Func<RaftMessage, bool>? which = null, int rounds = 100)
    {
        for (var i = 0; i < rounds && Deliver(which) > 0; i++)
        {
        }
    }

    /// <summary>Drops the messages in flight that match.</summary>
    public void Drop(Func<RaftMessage, bool> which) => InFlight.RemoveAll(m => which(m));

    public void Tick(string id, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _nodes[id].Tick();
            Pump(id);
        }
    }

    public void TickAll(int times = 1, Func<RaftMessage, bool>? deliver = null)
    {
        for (var i = 0; i < times; i++)
        {
            foreach (var id in _nodes.Keys.ToList())
                Tick(id);
            if (deliver is not null)
                Settle(deliver);
        }
    }

    /// <summary>Makes <paramref name="id"/> leader: it's told to start an election at once, and everything is delivered.</summary>
    public void Elect(string id, Func<RaftMessage, bool>? deliver = null)
    {
        var node = _nodes[id];
        var from = node.Configuration.Members.Select(m => m.Id).FirstOrDefault(m => m != id) ?? _nodes.Keys.First(k => k != id);
        node.Step(new RaftMessage(MessageKind.TimeoutNow, from, id, node.Term));
        Pump(id);
        Settle(deliver);
        if (node.Role != RaftRole.Leader)
            throw new InvalidOperationException($"{id} didn't win: {node.Role} in term {node.Term}");
    }

    /// <summary>Messages between these members only.</summary>
    public static Func<RaftMessage, bool> Among(params string[] ids) => m => ids.Contains(m.From) && ids.Contains(m.To);

    public Proposed Propose(string id, long value, ClientStamp? client = null)
    {
        var proposed = _nodes[id].Propose(Entry.Command("count", BitConverter.GetBytes(value), client));
        Pump(id);
        return proposed;
    }

    public long Count(string id) => ((Counter)States[id].Topic("count")!).Total;

    private sealed class Disk
    {
        public HardState Hard { get; set; }

        public Snapshot Snapshot { get; set; } = null!;

        public List<Entry> Entries { get; } = [];
    }

    /// <summary>Adds up what it's given.</summary>
    internal sealed class Counter : IRaftTopic
    {
        public string Name => "count";

        public long Total { get; private set; }

        public ReadOnlyMemory<byte> Apply(Entry entry)
        {
            Total += BitConverter.ToInt64(entry.Data.Span);
            return BitConverter.GetBytes(Total);
        }

        public byte[] Save() => BitConverter.GetBytes(Total);

        public void Restore(ReadOnlySpan<byte> bytes) => Total = bytes.Length >= 8 ? BitConverter.ToInt64(bytes) : 0;
    }
}

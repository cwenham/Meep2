using Meep2.Codec.State;
using Meep2.Daemon.Standby;
using Meep2.Raft;

namespace Meep2.Tests.Raft;

/// <summary>
/// A standby pipeline over the simulated group (standby.md): the member that leads, once its term's first entry is
/// committed, runs it and writes frames stamped with its term; the other voters follow over ordered links that break
/// when a message is lost, catching up from the leader's log or its snapshot. It uses the daemon's own rules: the
/// fence (<see cref="StandbyFence"/>), where a frame falls (<see cref="StateFolder.Place"/>), and how a follower catches
/// up (<see cref="StateGeneration.CatchUpFrom"/>). After every step it checks that:
/// <list type="bullet">
/// <item>no two members run it in the same term;</item>
/// <item>a member starts it from a folder no newer than its term;</item>
/// <item>a follower applies only frames that follow on from the state it has, so a position names one state;</item>
/// <item>a follower never applies a frame from a term older than its own Raft's (the fence);</item>
/// <item>and once the trouble is over, every voter follows the member that runs it.</item>
/// </list>
/// </summary>
internal sealed class SimStandby(RaftSimulation sim)
{
    private const int TickMs = 50;
    private const int CompactAfter = 16;

    private readonly Dictionary<string, Side> _sides = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _activeIn = [];
    private readonly Dictionary<(long Epoch, long Sequence), long> _states = [];

    /// <summary>Frames written by the members running it.</summary>
    public long Written { get; private set; }

    /// <summary>Frames applied by followers.</summary>
    public long Applied { get; private set; }

    /// <summary>Snapshots sent to followers too far behind, or whose state went another way.</summary>
    public int Snapshots { get; private set; }

    /// <summary>Frames a follower refused because a newer term had begun.</summary>
    public int Fenced { get; private set; }

    /// <summary>Members that stopped because a follower told them a newer term had begun.</summary>
    public int StoppedByFence { get; private set; }

    /// <summary>Voters left at the end whose Raft never heard from the leader, so they couldn't follow it.</summary>
    public int RaftStuck { get; private set; }

    /// <summary>Terms it ran in.</summary>
    public int Terms => _activeIn.Count;

    // A member's folder: a snapshot and the frames after it, each with the state it leads to.
    private sealed class Folder
    {
        public (long Epoch, long Sequence, long State) Snapshot;

        public List<(long Epoch, long Sequence, long State)> Frames { get; } = [];

        public (long Epoch, long Sequence, long State) Last => Frames.Count > 0 ? Frames[^1] : Snapshot;

        public void Add(long epoch, long sequence, long state)
        {
            Frames.Add((epoch, sequence, state));
            if (Frames.Count > CompactAfter)
                Install(Last);
        }

        public void Install((long Epoch, long Sequence, long State) at)
        {
            Snapshot = at;
            Frames.Clear();
        }
    }

    private sealed class Side(string id)
    {
        public string Id { get; } = id;

        public Folder Folder { get; } = new();

        public StandbyFence Fence { get; set; } = new();

        public long FencedTerm { get; set; }

        public long? ActiveTerm { get; set; }

        public List<Link> Served { get; } = [];

        public Link? Following { get; set; }

        public int Incarnation { get; set; }
    }

    // An ordered connection from a follower to the member it follows, which breaks rather than lose a message.
    private sealed class Link(string follower, string leader, int followerIncarnation, int leaderIncarnation)
    {
        public string Follower { get; } = follower;

        public string Leader { get; } = leader;

        public int FollowerIncarnation { get; } = followerIncarnation;

        public int LeaderIncarnation { get; } = leaderIncarnation;

        public bool Open { get; set; } = true;

        public long Term { get; set; }

        public long LastAt { get; set; }
    }

    private Side SideOf(string id)
    {
        if (!_sides.TryGetValue(id, out var side))
            _sides[id] = side = new Side(id);
        return side;
    }

    public void Booted(string id) => SideOf(id).Fence.Observe(SideOf(id).Folder.Last.Epoch);

    public void Crashed(string id)
    {
        var side = SideOf(id);
        Stop(side, "crashed");
        if (side.Following is { } following)
            following.Open = false;
        side.Following = null;
        side.Fence = new StandbyFence();
        side.FencedTerm = 0;
        side.Incarnation++;
    }

    public void Tick()
    {
        foreach (var member in sim.Machines.ToList())
        {
            if (member.Node is not { } node)
                continue;
            var side = SideOf(member.Id);
            var self = node.Configuration.Find(member.Id);
            var eligible = node.CommittedInTerm && self is { Role: MemberRole.Voter } && node.Term > side.FencedTerm;
            if (side.ActiveTerm is { } running && (!eligible || node.Term != running))
                Stop(side, $"no longer leads in term {running}");
            if (side.ActiveTerm is null && eligible)
                Start(side, node.Term);
            if (side.ActiveTerm is { } term)
            {
                if (sim.Random.Next(2) == 0)
                    Write(side, term);
                continue;
            }

            // Following: the member Raft says leads, while this one is a voter or learner and not a witness.
            var leader = node.Leader;
            var follows = self is { Role: not MemberRole.Witness } && leader is not null && leader != member.Id;
            if (side.Following is { } link && (!link.Open || !follows || link.Leader != leader))
            {
                link.Open = false;
                side.Following = null;
            }
            if (follows && side.Following is null && sim.Machine(leader!) is { IsUp: true })
            {
                side.Fence.Observe(node.Term);
                var at = side.Folder.Last;
                var opened = new Link(member.Id, leader!, side.Incarnation, SideOf(leader!).Incarnation);
                side.Following = opened;
                var seen = side.Fence.Seen;
                Carry(opened, toLeader: true, () => OnFollow(opened, at.Epoch, at.Sequence, seen));
            }
        }
        sim.At(TickMs, Tick);
    }

    private void Start(Side side, long term)
    {
        if (_activeIn.TryGetValue(term, out var other) && other != side.Id)
            throw new SimulationFailure($"standby: {side.Id} and {other} both ran the pipeline in term {term}");
        if (side.Folder.Last.Epoch > term)
            throw new SimulationFailure($"standby: {side.Id} started in term {term} from a folder at epoch {side.Folder.Last.Epoch}");
        _activeIn[term] = side.Id;
        side.ActiveTerm = term;
        if (side.Following is { } following)
            following.Open = false;
        side.Following = null;
        sim.Note($"standby: {side.Id} runs it in term {term} from {side.Folder.Last.Epoch}/{side.Folder.Last.Sequence}");
    }

    private void Stop(Side side, string why)
    {
        if (side.ActiveTerm is not { } term)
            return;
        sim.Note($"standby: {side.Id} stops running it in term {term}: {why}");
        side.ActiveTerm = null;
        foreach (var link in side.Served)
            link.Open = false;
        side.Served.Clear();
    }

    private void Write(Side side, long term)
    {
        var (_, sequence, parent) = side.Folder.Last;
        var frame = (Epoch: term, Sequence: sequence + 1, State: Next(parent, side.Id, term, sequence + 1));
        Record(side.Id, frame.Epoch, frame.Sequence, frame.State);
        side.Folder.Add(frame.Epoch, frame.Sequence, frame.State);
        Written++;
        side.Served.RemoveAll(l => !l.Open);
        foreach (var link in side.Served)
            Carry(link, toLeader: false, () => OnFrame(link, term, frame.Epoch, frame.Sequence, parent, frame.State));
    }

    // At the leader: a follower asks for frames from where it is.
    private void OnFollow(Link link, long epoch, long sequence, long followerTerm)
    {
        var side = SideOf(link.Leader);
        if (side.ActiveTerm is not { } term)
        {
            link.Open = false; // not-active
            return;
        }
        if (followerTerm > term)
        {
            side.FencedTerm = Math.Max(side.FencedTerm, followerTerm);
            StoppedByFence++;
            Stop(side, $"{link.Follower} knows of term {followerTerm}");
            link.Open = false;
            return;
        }
        link.Term = term;
        var folder = side.Folder;
        var frames = folder.Frames.Select(f => (f.Epoch, f.Sequence)).ToList();
        var skip = sim.Options.UnsafeCatchUpBySequence
            ? (sequence == folder.Snapshot.Sequence ? 0 : frames.FindIndex(f => f.Sequence == sequence) is var i and >= 0 ? i + 1 : (int?)null)
            : StateGeneration.CatchUpFrom(folder.Snapshot.Epoch, folder.Snapshot.Sequence, frames, epoch, sequence);
        if (skip is null)
        {
            var snapshot = folder.Snapshot;
            Snapshots++;
            Carry(link, toLeader: false, () => OnSnapshot(link, term, snapshot));
        }
        var parent = skip is { } n && n > 0 ? folder.Frames[n - 1].State : folder.Snapshot.State;
        foreach (var frame in folder.Frames.Skip(skip ?? 0))
        {
            var from = parent;
            Carry(link, toLeader: false, () => OnFrame(link, term, frame.Epoch, frame.Sequence, from, frame.State));
            parent = frame.State;
        }
        side.Served.Add(link);
    }

    // At a follower: the fence, as StandbyFollower has it; then where the frame falls.
    private bool Admit(Side side, Link link, long term)
    {
        if (sim.Machine(side.Id)?.Node is { } node)
            side.Fence.Observe(node.Term);
        if (sim.Options.UnsafeNoFence || side.Fence.Admit(term))
            return true;
        Fenced++;
        link.Open = false;
        var seen = side.Fence.Seen;
        CarryLoose(side.Id, link.Leader, () => OnFenced(link.Leader, seen));
        return false;
    }

    private void OnSnapshot(Link link, long term, (long Epoch, long Sequence, long State) snapshot)
    {
        var side = SideOf(link.Follower);
        if (!Admit(side, link, term))
            return;
        Record(side.Id, snapshot.Epoch, snapshot.Sequence, snapshot.State);
        side.Folder.Install(snapshot);
        CheckFence(side, term);
    }

    private void OnFrame(Link link, long term, long epoch, long sequence, long parent, long state)
    {
        var side = SideOf(link.Follower);
        if (!Admit(side, link, term))
            return;
        var at = side.Folder.Last;
        switch (StateFolder.Place(at.Epoch, at.Sequence, epoch, sequence))
        {
            case FollowResult.Had:
                return;
            case FollowResult.Stale:
                Fenced++;
                link.Open = false;
                var seen = Math.Max(side.Fence.Seen, at.Epoch);
                CarryLoose(side.Id, link.Leader, () => OnFenced(link.Leader, seen));
                return;
            case FollowResult.Gap:
                link.Open = false; // follows again, from where it is
                return;
        }
        if (parent != at.State)
            throw new SimulationFailure($"standby: {side.Id} applied frame {epoch}/{sequence} from {link.Leader}, which follows on from a state it doesn't have (it was at {at.Epoch}/{at.Sequence})");
        Record(side.Id, epoch, sequence, state);
        side.Folder.Add(epoch, sequence, state);
        Applied++;
        CheckFence(side, term);
    }

    private void CheckFence(Side side, long term)
    {
        if (sim.Machine(side.Id)?.Node is { } node && term < node.Term)
            throw new SimulationFailure($"standby: {side.Id} took state from term {term} when its own Raft was in term {node.Term}");
    }

    private void OnFenced(string leader, long term)
    {
        var side = SideOf(leader);
        side.FencedTerm = Math.Max(side.FencedTerm, term);
        if (side.ActiveTerm is { } running && running <= term)
        {
            StoppedByFence++;
            Stop(side, $"a follower knows of term {term}");
        }
    }

    // A position names one state: only one member writes in each epoch, and followers apply only what follows on.
    private void Record(string by, long epoch, long sequence, long state)
    {
        if (_states.TryGetValue((epoch, sequence), out var known) && known != state)
            throw new SimulationFailure($"standby: {by} has a different state at {epoch}/{sequence} than another member had");
        _states[(epoch, sequence)] = state;
    }

    private static long Next(long parent, string writer, long epoch, long sequence)
    {
        unchecked
        {
            var mixed = (parent * 1_000_003) ^ (epoch * 7_919) ^ (sequence * 104_729);
            foreach (var c in writer)
                mixed = (mixed * 31) + c;
            return mixed;
        }
    }

    // Sends along a link, in order; a message the network loses breaks the link, as a TCP connection would.
    private void Carry(Link link, bool toLeader, Action deliver)
    {
        var (from, to) = toLeader ? (link.Follower, link.Leader) : (link.Leader, link.Follower);
        if (!link.Open)
            return;
        if (sim.Cut(from, to) || (!sim.TroubleOver && sim.Random.NextDouble() < sim.Options.Drop))
        {
            link.Open = false;
            return;
        }
        var at = Math.Max(link.LastAt, sim.Now + 1 + sim.Random.Next(sim.Options.MaxDelayMs));
        link.LastAt = at;
        sim.At(at - sim.Now, () =>
        {
            if (!link.Open)
                return;
            if (SideOf(link.Follower).Incarnation != link.FollowerIncarnation || SideOf(link.Leader).Incarnation != link.LeaderIncarnation
                || sim.Machine(to) is not { IsUp: true })
            {
                link.Open = false; // the other end crashed: the connection breaks
                return;
            }
            deliver();
        });
    }

    // A last word on a link that's closing: it may be lost.
    private void CarryLoose(string from, string to, Action deliver)
    {
        if (sim.Cut(from, to) || (!sim.TroubleOver && sim.Random.NextDouble() < sim.Options.Drop))
            return;
        sim.At(1 + sim.Random.Next(sim.Options.MaxDelayMs), () =>
        {
            if (sim.Machine(to) is { IsUp: true })
                deliver();
        });
    }

    /// <summary>Once the trouble is over: one member runs it, and every voter follows it to within a few frames.</summary>
    public void CheckConverged()
    {
        var deadline = sim.Now + 15_000;
        var why = "";
        while (sim.Now < deadline)
        {
            sim.RunFor(250);
            var active = _sides.Values.Where(s => s.ActiveTerm is not null && sim.Machine(s.Id) is { IsUp: true }).ToList();
            if (active.Count != 1)
            {
                why = $"{active.Count} members run it";
                continue;
            }
            var leader = active[0];
            var node = sim.Machine(leader.Id)!.Node!;
            var last = leader.Folder.Last;
            // Only voters whose Raft has heard from the leader: one that was away while the leader joined can be left
            // ignoring it, which is Raft's to mend (RaftNode.Step drops messages from members it doesn't know of).
            var voters = node.Configuration.Members
                .Where(m => m.Role == MemberRole.Voter && m.Id != leader.Id && sim.Machine(m.Id) is { IsUp: true })
                .ToList();
            RaftStuck = voters.Count(m => sim.Machine(m.Id)!.Node!.Leader != leader.Id);
            var behind = voters
                .Where(m => sim.Machine(m.Id)!.Node!.Leader == leader.Id)
                .Select(m => SideOf(m.Id))
                .Where(s => s.Folder.Last.Epoch != last.Epoch || last.Sequence - s.Folder.Last.Sequence > 3)
                .Select(s => $"{s.Id} at {s.Folder.Last.Epoch}/{s.Folder.Last.Sequence} (fence {s.Fence.Seen}; {(s.Following is { } f ? $"link to {f.Leader}, {(f.Open ? "open" : "closed")}" : "no link")})")
                .ToList();
            if (behind.Count == 0)
                return;
            why = $"{leader.Id} runs it at {last.Epoch}/{last.Sequence}, and {string.Join(", ", behind)}";
        }
        throw new SimulationFailure($"standby: the voters never caught up once the trouble was over: {why}");
    }
}

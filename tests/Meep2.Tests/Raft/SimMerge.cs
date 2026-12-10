using Meep2.Raft;
using Meep2.SDK.State;

namespace Meep2.Tests.Raft;

/// <summary>
/// A merged pipeline over the simulated group (merging.md): every member of the group counts and writes latest values
/// at random, sends what changed to every other member it knows of over the simulated network (which drops, repeats,
/// delays and cuts), and now and then its whole state, as a new connection does. Members join and leave as the
/// simulation changes the group, and crash and come back with what they'd written. It checks that:
/// <list type="bullet">
/// <item>whenever a member sees the group change, keys move only from a voter that left or to one that joined (Q592);</item>
/// <item>once the trouble is over, every member of the group has the same counters and latest values;</item>
/// <item>each member's part of every counter is everything it counted, so nothing a member of the group counted is lost;</item>
/// <item>and every key has exactly one owner among them.</item>
/// </list>
/// </summary>
internal sealed class SimMerge(RaftSimulation sim)
{
    private const int TickMs = 50;
    private const int Keys = 12;
    private readonly Dictionary<string, Side> _sides = new(StringComparer.Ordinal);

    /// <summary>Values written, counts made and removals, by every member.</summary>
    public long Writes { get; private set; }

    /// <summary>Deltas and whole states delivered and merged.</summary>
    public long Merges { get; private set; }

    /// <summary>Changes of the group checked for keys moving only to or from the member that joined or left.</summary>
    public int OwnerChanges { get; private set; }

    /// <summary>Keys that changed owner in those changes.</summary>
    public long KeysMoved { get; private set; }

    private sealed class SimTime(RaftSimulation sim) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(sim.Now);
    }

    // A member's merged state, kept as if on disk: a crash loses nothing written.
    private sealed class Side(string id, TimeProvider time)
    {
        public string Id { get; } = id;

        public HybridClock Clock { get; } = new(time);

        public Dictionary<string, PnCounter> Counters { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, LatestValue<long>> Latest { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);

        // What it counted itself, in all, for each key.
        public Dictionary<string, (long Added, long Taken)> Own { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string>? Voters { get; set; }

        public int Ticks { get; set; }
    }

    private Side SideOf(string id)
    {
        if (!_sides.TryGetValue(id, out var side))
            _sides[id] = side = new Side(id, new SimTime(sim));
        return side;
    }

    private static string Key(int i) => $"k{i}";

    public void Tick()
    {
        foreach (var member in sim.Machines.ToList())
        {
            if (member.Node is not { } node)
                continue;
            var side = SideOf(member.Id);
            side.Ticks++;
            CheckOwners(side, node.Configuration);
            var self = node.Configuration.Find(member.Id);
            if (self is { Role: not MemberRole.Learner } && sim.Random.Next(3) == 0)
                WriteSomething(side);
            var others = node.Configuration.Members.Where(m => m.Id != member.Id).Select(m => m.Id).ToList();
            if (side.Changed.Count > 0)
            {
                var delta = Delta(side, side.Changed);
                side.Changed.Clear();
                foreach (var other in others)
                    Send(member.Id, other, delta);
            }
            if (side.Ticks % 20 == 0 && others.Count > 0)
            {
                // A new connection to one of them: it takes this member's whole state (Q590).
                Send(member.Id, others[sim.Random.Next(others.Count)], Delta(side, [.. side.Counters.Keys.Concat(side.Latest.Keys).Distinct()]));
            }
        }
        sim.At(TickMs, Tick);
    }

    private void WriteSomething(Side side)
    {
        var key = Key(sim.Random.Next(Keys));
        Writes++;
        switch (sim.Random.Next(4))
        {
            case 0 or 1:
                var amount = sim.Random.Next(-2, 5);
                if (!side.Counters.TryGetValue(key, out var counter))
                    side.Counters[key] = counter = new PnCounter();
                counter.Add(side.Id, amount);
                var own = side.Own.GetValueOrDefault(key);
                side.Own[key] = amount >= 0 ? (own.Added + amount, own.Taken) : (own.Added, own.Taken - amount);
                break;
            case 2:
                Set(side, key, new LatestValue<long>(0, side.Clock.Now(), side.Id, false, sim.NewValue()));
                break;
            default:
                Set(side, key, new LatestValue<long>(0, side.Clock.Now(), side.Id, true, 0));
                break;
        }
        side.Changed.Add(key);
    }

    private static bool Set(Side side, string key, LatestValue<long> value)
    {
        if (side.Latest.TryGetValue(key, out var held) && !value.After(held))
            return false;
        side.Latest[key] = value;
        return true;
    }

    // What a member sends: each key's whole counter and latest value, as a frame carries them.
    private static (Dictionary<string, PnCounter> Counters, Dictionary<string, LatestValue<long>> Latest) Delta(Side side, IEnumerable<string> keys)
    {
        var counters = new Dictionary<string, PnCounter>(StringComparer.Ordinal);
        var latest = new Dictionary<string, LatestValue<long>>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (side.Counters.TryGetValue(key, out var counter))
                counters[key] = counter.Clone();
            if (side.Latest.TryGetValue(key, out var value))
                latest[key] = value;
        }
        return (counters, latest);
    }

    private void Send(string from, string to, (Dictionary<string, PnCounter> Counters, Dictionary<string, LatestValue<long>> Latest) delta)
    {
        if (sim.Cut(from, to))
            return;
        if (!sim.TroubleOver && sim.Random.NextDouble() < sim.Options.Drop)
            return;
        var copies = !sim.TroubleOver && sim.Random.NextDouble() < sim.Options.Duplicate ? 2 : 1;
        for (var i = 0; i < copies; i++)
        {
            sim.At(1 + sim.Random.Next(sim.Options.MaxDelayMs), () =>
            {
                if (sim.Machine(to) is not { IsUp: true })
                    return;
                Merge(SideOf(to), delta);
            });
        }
    }

    // Merges what another member sent: what changed here is passed on one hop, as the daemon's own log does (Q591).
    private void Merge(Side side, (Dictionary<string, PnCounter> Counters, Dictionary<string, LatestValue<long>> Latest) delta)
    {
        Merges++;
        foreach (var (key, counter) in delta.Counters)
        {
            if (!side.Counters.TryGetValue(key, out var held))
                side.Counters[key] = held = new PnCounter();
            if (held.Merge(counter))
                side.Changed.Add(key);
        }
        foreach (var (key, value) in delta.Latest)
        {
            side.Clock.Observe(value.Stamp);
            if (Set(side, key, value))
                side.Changed.Add(key);
        }
    }

    // Keys move only from a voter that left, or to one that joined (Q592).
    private void CheckOwners(Side side, Configuration configuration)
    {
        var voters = configuration.Members.Where(m => m.Role == MemberRole.Voter).Select(m => m.Id).Order(StringComparer.Ordinal).ToList();
        if (side.Voters is { } before && !before.SequenceEqual(voters))
        {
            if (before.Count > 0 && voters.Count > 0)
            {
                OwnerChanges++;
                var old = new StateOwners(side.Id, before);
                var now = new StateOwners(side.Id, voters);
                for (var i = 0; i < 200; i++)
                {
                    var key = $"owned-{i}";
                    var (from, to) = (old.OwnerOf(key)!, now.OwnerOf(key)!);
                    if (from == to)
                        continue;
                    KeysMoved++;
                    if (voters.Contains(from) && before.Contains(to))
                        throw new SimulationFailure($"merge: {key} moved from {from} to {to} when the voters went from [{string.Join(", ", before)}] to [{string.Join(", ", voters)}], though neither left or joined");
                }
            }
        }
        side.Voters = voters;
    }

    private string Describe(Side side) =>
        string.Join(" ", Enumerable.Range(0, Keys).Select(Key).Select(k =>
            $"{k}={(side.Counters.TryGetValue(k, out var c) ? c.ToString() : "-")}/{(side.Latest.TryGetValue(k, out var v) ? (v.Removed ? "x" : v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) : "-")}"));

    /// <summary>Once the trouble is over: every member of the group ends with the same state, nothing counted is lost, and each key has one owner.</summary>
    public void CheckConverged()
    {
        var deadline = sim.Now + 15_000;
        var why = "";
        while (sim.Now < deadline)
        {
            sim.RunFor(500);
            var leader = sim.Machines.FirstOrDefault(m => m.Node is { Role: RaftRole.Leader, CommittedInTerm: true });
            if (leader?.Node is not { } node)
            {
                why = "no leader";
                continue;
            }
            var members = node.Configuration.Members.Where(m => m.Role != MemberRole.Learner).Select(m => SideOf(m.Id)).ToList();
            var first = Describe(members[0]);
            var apart = members.Where(m => Describe(m) != first).ToList();
            if (apart.Count > 0)
            {
                why = $"{apart.Count} of {members.Count} members differ: {members[0].Id} has {first}; {string.Join("; ", apart.Select(a => $"{a.Id} has {Describe(a)}"))}";
                continue;
            }
            foreach (var member in members)
            {
                foreach (var (key, own) in member.Own)
                {
                    var part = members[0].Counters.GetValueOrDefault(key)?.Parts.FirstOrDefault(p => p.Replica == member.Id) ?? default;
                    if (part.Added != own.Added || part.Taken != own.Taken)
                        throw new SimulationFailure($"merge: {member.Id} counted +{own.Added} -{own.Taken} for {key}, but the group has +{part.Added} -{part.Taken}");
                }
            }
            var voters = node.Configuration.Members.Where(m => m.Role == MemberRole.Voter).Select(m => m.Id).ToList();
            var views = members.Select(m => new StateOwners(m.Id, voters)).ToList();
            for (var i = 0; i < 200; i++)
            {
                var key = $"owned-{i}";
                var owners = views.Count(v => v.Owns(key));
                if (owners != 1)
                    throw new SimulationFailure($"merge: {key} has {owners} owners among [{string.Join(", ", members.Select(m => m.Id))}]");
            }
            return;
        }
        throw new SimulationFailure($"merge: the members never converged once the trouble was over: {why}");
    }
}

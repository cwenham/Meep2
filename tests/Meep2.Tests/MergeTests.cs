using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.SDK.State;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Merging (merging.md): property tests, over thousands of random cases, that merging counters and latest values is
/// commutative, associative and idempotent, both as the pure rules and through the containers and their encoding;
/// tombstones; and the hybrid clock.
/// </summary>
public class MergeTests
{
    private const int Cases = 2000;
    private static readonly string[] Daemons = ["a", "b", "c"];
    private static readonly ContainerId Counts = new(0, "Pipeline", null, "tree:topics");
    private static readonly ContainerId Keys = new(2, "Expect", null, "keys");

    // One daemon's state of a merged pipeline.
    private sealed class Daemon(string id, TimeProvider time) : ModuleState(time)
    {
        public override bool IsSaved => true;

        public override bool Merges => true;

        public override string Replica => id;
    }

    // ───── The pure rules ─────

    private static PnCounter RandomCounter(Random random)
    {
        var counter = new PnCounter();
        for (var i = random.Next(6); i > 0; i--)
            counter.Add(Daemons[random.Next(Daemons.Length)], random.Next(-5, 10));
        return counter;
    }

    private static PnCounter Merged(PnCounter a, PnCounter b)
    {
        var merged = a.Clone();
        merged.Merge(b);
        return merged;
    }

    [Test]
    public async Task Counters_merge_commutatively_associatively_and_idempotently()
    {
        var random = new Random(587);
        for (var i = 0; i < Cases; i++)
        {
            var (a, b, c) = (RandomCounter(random), RandomCounter(random), RandomCounter(random));
            await Assert.That(Merged(a, b).SameAs(Merged(b, a))).IsTrue();
            await Assert.That(Merged(Merged(a, b), c).SameAs(Merged(a, Merged(b, c)))).IsTrue();
            await Assert.That(Merged(a, a).SameAs(a)).IsTrue();
            await Assert.That(Merged(a, b).Value).IsEqualTo(Merged(a, b).Parts.Sum(p => p.Added - p.Taken));
        }
    }

    [Test]
    public async Task A_counter_adds_up_what_every_daemon_added_whatever_order_their_parts_arrive_in()
    {
        var random = new Random(588);
        for (var i = 0; i < 200; i++)
        {
            // Each daemon counts on its own, sending its counter after each step; the copies arrive shuffled and repeated.
            var own = Daemons.ToDictionary(d => d, _ => new PnCounter());
            var sent = new List<PnCounter>();
            long total = 0;
            for (var step = 0; step < 30; step++)
            {
                var daemon = Daemons[random.Next(Daemons.Length)];
                var amount = random.Next(-3, 8);
                own[daemon].Add(daemon, amount);
                total += amount;
                sent.Add(own[daemon].Clone());
            }
            var received = new PnCounter();
            foreach (var copy in sent.Concat(sent.Take(10)).OrderBy(_ => random.Next()))
                received.Merge(copy);
            await Assert.That(received.Value).IsEqualTo(total);
        }
    }

    [Test]
    public async Task Resetting_takes_away_only_what_this_daemon_has_seen()
    {
        var a = new PnCounter();
        a.Add("a", 5);
        var b = a.Clone();
        b.Add("b", 3); // learned on b, not yet seen on a
        a.Reset("a");
        await Assert.That(a.Value).IsEqualTo(0);
        a.Merge(b);
        await Assert.That(a.Value).IsEqualTo(3);
    }

    private static LatestValue<string> RandomLatest(Random random)
    {
        var removed = random.Next(5) == 0;
        return new LatestValue<string>(random.Next(3), new HybridStamp(random.Next(4), random.Next(3)), Daemons[random.Next(Daemons.Length)], removed, removed ? null : $"v{random.Next(1000)}");
    }

    [Test]
    public async Task Latest_values_merge_commutatively_associatively_and_idempotently()
    {
        var random = new Random(589);
        for (var i = 0; i < Cases; i++)
        {
            var (a, b, c) = (RandomLatest(random), RandomLatest(random), RandomLatest(random));
            // Two writes with the same rank, stamp and daemon are one write: the daemon's clock never repeats a stamp.
            if (a.Rank == b.Rank && a.Stamp == b.Stamp && a.Replica == b.Replica)
                b = a;
            if (c.Rank == b.Rank && c.Stamp == b.Stamp && c.Replica == b.Replica)
                c = b;
            if (c.Rank == a.Rank && c.Stamp == a.Stamp && c.Replica == a.Replica)
                c = a;
            await Assert.That(LatestValue<string>.Merge(a, b)).IsEqualTo(LatestValue<string>.Merge(b, a));
            await Assert.That(LatestValue<string>.Merge(LatestValue<string>.Merge(a, b), c)).IsEqualTo(LatestValue<string>.Merge(a, LatestValue<string>.Merge(b, c)));
            await Assert.That(LatestValue<string>.Merge(a, a)).IsEqualTo(a);
        }
    }

    [Test]
    public async Task Rank_comes_before_the_clock()
    {
        var seen = new LatestValue<string>(10, new HybridStamp(1, 0), "a", false, "seen later");
        var reported = new LatestValue<string>(5, new HybridStamp(99, 0), "b", false, "reported about an older sighting");
        await Assert.That(LatestValue<string>.Merge(reported, seen).Value).IsEqualTo("seen later");
    }

    // ───── Through the containers and their encoding ─────

    // Random writes on each daemon's containers, each daemon's chunks kept as it wrote them, frame by frame.
    private static (Dictionary<string, Daemon> Daemons, List<(string From, ContainerId Id, byte[] Chunk)> Chunks, long Total) Write(Random random, FakeTime time)
    {
        var daemons = Daemons.ToDictionary(d => d, d => new Daemon(d, time));
        var chunks = new List<(string, ContainerId, byte[])>();
        long total = 0;
        for (var step = 0; step < 40; step++)
        {
            var name = Daemons[random.Next(Daemons.Length)];
            var daemon = daemons[name];
            var counters = daemon.Counters<string>("tree:topics");
            var latest = daemon.Latest<string, string>("keys");
            var key = $"k{random.Next(6)}";
            switch (random.Next(4))
            {
                case 0:
                    var amount = random.Next(-2, 6);
                    counters.Add(key, amount);
                    total += amount;
                    break;
                case 1:
                    latest[key] = $"{name}{step}";
                    break;
                case 2:
                    latest.Remove(key);
                    break;
                default:
                    time.Advance(TimeSpan.FromMilliseconds(random.Next(3)));
                    break;
            }
            if (random.Next(3) == 0)
            {
                // A flush: what changed, as a frame would carry it.
                if (StateChunks.Write(Counts, counters, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions()) is { } c)
                    chunks.Add((name, Counts, c));
                if (StateChunks.Write(Keys, latest, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions()) is { } l)
                    chunks.Add((name, Keys, l));
            }
        }
        foreach (var (name, daemon) in daemons)
        {
            if (StateChunks.Write(Counts, daemon.Counters<string>("tree:topics"), all: false, time.GetUtcNow().UtcDateTime, new WriteOptions()) is { } c)
                chunks.Add((name, Counts, c));
            if (StateChunks.Write(Keys, daemon.Latest<string, string>("keys"), all: false, time.GetUtcNow().UtcDateTime, new WriteOptions()) is { } l)
                chunks.Add((name, Keys, l));
        }
        return (daemons, chunks, total);
    }

    // A fresh daemon that has merged these chunks in this order.
    private static Daemon Receive(IEnumerable<(string From, ContainerId Id, byte[] Chunk)> chunks, FakeTime time)
    {
        var daemon = new Daemon("z", time);
        foreach (var (_, id, chunk) in chunks)
        {
            StateContainer container = id == Counts ? daemon.Counters<string>("tree:topics") : daemon.Latest<string, string>("keys");
            SavedContainer.Read(chunk, BuildOptions.Default).MergeInto(container, whole: false);
        }
        return daemon;
    }

    private static string Contents(Daemon daemon)
    {
        var counters = daemon.Counters<string>("tree:topics");
        var latest = daemon.Latest<string, string>("keys");
        var lines = counters.Keys.Order(StringComparer.Ordinal).Select(k => $"{k}={counters[k]} [{string.Join(",", counters.PartsOf(k))}]")
            .Concat(Enumerable.Range(0, 6).Select(i => $"k{i}").Select(k => latest.LatestOf(k) is { } v ? $"{k}: {v}" : $"{k}: none"));
        return string.Join("\n", lines);
    }

    [Test]
    public async Task Containers_converge_whatever_order_and_however_often_frames_arrive()
    {
        var random = new Random(590);
        for (var i = 0; i < 300; i++)
        {
            var time = new FakeTime();
            var (_, chunks, total) = Write(random, time);
            var inOrder = Receive(chunks, time);
            var shuffled = Receive(chunks.OrderBy(_ => random.Next()), time);
            var repeated = Receive(chunks.Concat(chunks.Where(_ => random.Next(2) == 0)).OrderBy(_ => random.Next()), time);
            await Assert.That(Contents(shuffled)).IsEqualTo(Contents(inOrder));
            await Assert.That(Contents(repeated)).IsEqualTo(Contents(inOrder));
            await Assert.That(inOrder.Counters<string>("tree:topics").Values.Sum()).IsEqualTo(total);
        }
    }

    [Test]
    public async Task Daemons_merging_each_others_whole_state_end_the_same()
    {
        var random = new Random(591);
        for (var i = 0; i < 300; i++)
        {
            var time = new FakeTime();
            var (daemons, _, total) = Write(random, time);

            // Each takes the others' whole state, in a random order of daemons, twice over.
            foreach (var round in Enumerable.Range(0, 2))
            {
                foreach (var to in Daemons.OrderBy(_ => random.Next()))
                {
                    foreach (var from in Daemons.Where(d => d != to).OrderBy(_ => random.Next()))
                    {
                        var now = time.GetUtcNow().UtcDateTime;
                        var counts = StateChunks.Write(Counts, daemons[from].Counters<string>("tree:topics"), all: true, now, new WriteOptions())!;
                        var keys = StateChunks.Write(Keys, daemons[from].Latest<string, string>("keys"), all: true, now, new WriteOptions())!;
                        SavedContainer.Read(counts, BuildOptions.Default).MergeInto(daemons[to].Counters<string>("tree:topics"), whole: true);
                        SavedContainer.Read(keys, BuildOptions.Default).MergeInto(daemons[to].Latest<string, string>("keys"), whole: true);
                    }
                }
            }
            var first = Contents(daemons["a"]).Replace("\nz", "", StringComparison.Ordinal);
            await Assert.That(Contents(daemons["b"])).IsEqualTo(Contents(daemons["a"]));
            await Assert.That(Contents(daemons["c"])).IsEqualTo(Contents(daemons["a"]));
            await Assert.That(daemons["a"].Counters<string>("tree:topics").Values.Sum()).IsEqualTo(total);
            await Assert.That(first.Length).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task Merging_tells_the_module_only_what_changed()
    {
        var time = new FakeTime();
        var (a, b) = (new Daemon("a", time), new Daemon("b", time));
        var counts = b.Counters<string>("n");
        var told = new List<(string, long, long)>();
        counts.Merged = (key, before, after) => told.Add((key, before, after));
        a.Counters<string>("n").Add("x", 4);
        var chunk = StateChunks.Write(Counts, a.Counters<string>("n"), all: true, time.GetUtcNow().UtcDateTime, new WriteOptions())!;
        SavedContainer.Read(chunk, BuildOptions.Default).MergeInto(counts, whole: false);
        SavedContainer.Read(chunk, BuildOptions.Default).MergeInto(counts, whole: false);
        await Assert.That(told).IsEquivalentTo([("x", 0L, 4L)]);

        // What was merged in is written to b's own log, so it's passed on one hop (Q591), and isn't written again.
        await Assert.That(StateChunks.Write(Counts, counts, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions())).IsNotNull();
        SavedContainer.Read(chunk, BuildOptions.Default).MergeInto(counts, whole: false);
        await Assert.That(StateChunks.Write(Counts, counts, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions())).IsNull();
    }

    // ───── Tombstones ─────

    [Test]
    public async Task A_removal_wins_over_the_write_before_it_and_loses_to_one_after()
    {
        var time = new FakeTime();
        var (a, b) = (new Daemon("a", time), new Daemon("b", time));
        var keys = a.Latest<string, string>("keys");
        var other = b.Latest<string, string>("keys");
        keys["k"] = "first";
        other["k"] = "older"; // written before the removal
        time.Advance(TimeSpan.FromMilliseconds(5));
        keys.Remove("k");
        var removal = StateChunks.Write(Keys, keys, all: true, time.GetUtcNow().UtcDateTime, new WriteOptions())!;

        SavedContainer.Read(removal, BuildOptions.Default).MergeInto(other, whole: false);
        await Assert.That(other.ContainsKey("k")).IsFalse();
        await Assert.That(other.Tombstones).IsEqualTo(1);

        time.Advance(TimeSpan.FromMilliseconds(5));
        other["k"] = "after";
        SavedContainer.Read(StateChunks.Write(Keys, other, all: true, time.GetUtcNow().UtcDateTime, new WriteOptions())!, BuildOptions.Default).MergeInto(keys, whole: false);
        await Assert.That(keys["k"]).IsEqualTo("after");
    }

    [Test]
    public async Task Tombstones_go_after_the_time_they_are_kept_and_nothing_older_comes_back()
    {
        var time = new FakeTime();
        var a = new Daemon("a", time);
        var keys = a.Latest<string, string>("keys");
        keys["gone"] = "x";
        keys.Remove("gone");
        var oldWrite = StateChunks.Write(Keys, new Daemon("b", time).Latest<string, string>("keys").Also(k => k["gone"] = "stale"), all: true, time.GetUtcNow().UtcDateTime, new WriteOptions())!;
        _ = StateChunks.Write(Keys, keys, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions());
        time.Advance(TimeSpan.FromDays(8));
        keys["other"] = "y"; // tombstones go at the next flush that writes the container
        _ = StateChunks.Write(Keys, keys, all: false, time.GetUtcNow().UtcDateTime, new WriteOptions());
        await Assert.That(keys.Tombstones).IsEqualTo(0);

        // A daemon that was away for longer sends what it had from before: it's older than any tombstone, so ignored.
        SavedContainer.Read(oldWrite, BuildOptions.Default).MergeInto(keys, whole: false);
        await Assert.That(keys.ContainsKey("gone")).IsFalse();
    }

    [Test]
    public async Task Taking_a_whole_state_forgets_what_is_too_old_to_have_a_tombstone_there()
    {
        var time = new FakeTime();
        var away = new Daemon("a", time).Latest<string, string>("keys");
        away["old"] = "from before";
        time.Advance(TimeSpan.FromDays(8));
        away["new"] = "recent";
        var others = new Daemon("b", time).Latest<string, string>("keys");
        others["other"] = "theirs";
        SavedContainer.Read(StateChunks.Write(Keys, others, all: true, time.GetUtcNow().UtcDateTime, new WriteOptions())!, BuildOptions.Default).MergeInto(away, whole: true);
        await Assert.That(away.Keys.Order(StringComparer.Ordinal)).IsEquivalentTo(["new", "other"]);
    }

    [Test]
    public async Task A_lower_ranked_write_here_gives_way_to_the_value_held()
    {
        var time = new FakeTime();
        var keys = new Daemon("a", time).Latest<string, long>("seen");
        keys.Rank = v => v;
        var told = new List<string>();
        keys.Merged = told.Add;
        keys["k"] = 10;
        keys["k"] = 5;
        await Assert.That(keys["k"]).IsEqualTo(10);
        await Assert.That(told).IsEquivalentTo(["k"]);
    }

    // ───── The clock ─────

    [Test]
    public async Task The_hybrid_clock_never_goes_back_and_moves_past_what_it_sees()
    {
        var time = new FakeTime();
        var clock = new HybridClock(time);
        var first = clock.Now();
        var second = clock.Now();
        await Assert.That(second > first).IsTrue();
        clock.Observe(new HybridStamp(first.Ms + 60_000, 7));
        var third = clock.Now();
        await Assert.That(third).IsEqualTo(new HybridStamp(first.Ms + 60_000, 8));
        time.Advance(TimeSpan.FromMinutes(2));
        await Assert.That(clock.Now().Ms).IsEqualTo(time.GetUtcNow().ToUnixTimeMilliseconds());

        HybridStamp? ahead = null;
        clock.TooFarAhead = s => ahead = s;
        var wild = new HybridStamp(time.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromDays(2).TotalMilliseconds, 0);
        clock.Observe(wild);
        await Assert.That(ahead).IsEqualTo(wild);
        await Assert.That(clock.Now() < wild).IsTrue();
    }
}

internal static class AlsoExtension
{
    public static T Also<T>(this T value, Action<T> act)
    {
        act(value);
        return value;
    }
}

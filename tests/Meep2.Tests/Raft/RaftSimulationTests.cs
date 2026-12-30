using Meep2.Raft;

namespace Meep2.Tests.Raft;

/// <summary>
/// The deterministic simulation (raft.md, "The simulation"): many seeded runs, each with a network that drops, delays,
/// repeats and reorders, partitions, crashes and restarts with disks that lose what wasn't synced, clients that retry
/// and read, and members added and removed, checking the safety properties after every step. A failure names its seed.
/// Set RAFT_SEEDS to run more seeds than the default.
/// </summary>
public class RaftSimulationTests
{
    private static int Seeds(int usual) =>
        int.TryParse(Environment.GetEnvironmentVariable("RAFT_SEEDS"), out var seeds) && seeds > 0 ? seeds : usual;

    private static int First => int.TryParse(Environment.GetEnvironmentVariable("RAFT_FIRST_SEED"), out var first) ? first : 1;

    private static async Task RunSeeds(int count, SimulationOptions options)
    {
        var failures = new List<string>();
        for (var seed = First; seed < First + count; seed++)
        {
            try
            {
                new RaftSimulation(seed, options).Run();
            }
            catch (SimulationFailure failure)
            {
                failures.Add(failure.Message);
                if (failures.Count >= 5)
                    break;
            }
        }
        await Assert.That(failures).IsEmpty().Because(string.Join("\n\n", failures));
    }

    [Test]
    public async Task Three_members_through_every_kind_of_trouble() =>
        await RunSeeds(Seeds(300), new SimulationOptions());

    [Test]
    public async Task Five_members_through_every_kind_of_trouble() =>
        await RunSeeds(Seeds(150), new SimulationOptions { Members = 5 });

    [Test]
    public async Task Two_voters_and_a_witness() =>
        await RunSeeds(Seeds(200), new SimulationOptions { Witness = true, MembershipChanges = false });

    [Test]
    public async Task Reads_on_the_leaders_lease() =>
        await RunSeeds(Seeds(200), new SimulationOptions { Lease = true });

    [Test]
    public async Task A_rough_network_with_small_snapshot_pieces() =>
        await RunSeeds(Seeds(150), new SimulationOptions { Drop = 0.2, Duplicate = 0.1, MaxDelayMs = 200, SnapshotEvery = 15, SnapshotChunkBytes = 16 });

    [Test]
    public async Task Trouble_every_half_second() =>
        await RunSeeds(Seeds(150), new SimulationOptions { TroubleEveryMs = 500, MaxDownMs = 1500 });

    [Test]
    public async Task Hosts_that_take_input_while_they_save() =>
        await RunSeeds(Seeds(100), new SimulationOptions { SavesAside = true, MaxSyncMs = 100, SnapshotEvery = 10, Clients = 6 });

    [Test]
    public async Task The_same_seed_gives_the_same_run()
    {
        var first = new RaftSimulation(42).Run();
        var second = new RaftSimulation(42).Run();
        await Assert.That(second.Events).IsEqualTo(first.Events);
        await Assert.That(second.Commits).IsEqualTo(first.Commits);
        await Assert.That(second.Elections).IsEqualTo(first.Elections);
    }

    [Test]
    public async Task The_runs_reach_every_risky_part()
    {
        RaftSimulation[] Runs(SimulationOptions options) => [.. Enumerable.Range(1, 40).Select(seed => new RaftSimulation(seed, options).Run())];
        var usual = Runs(new SimulationOptions());
        var lease = Runs(new SimulationOptions { Lease = true });
        var witness = Runs(new SimulationOptions { Witness = true, MembershipChanges = false });
        var aside = Runs(new SimulationOptions { SavesAside = true, MaxSyncMs = 100, SnapshotEvery = 10, Clients = 6 });
        Console.WriteLine($"saving aside: {aside.Sum(r => r.SnapshotsWhileWritten)} snapshots taken with entries unsaved, of {aside.Sum(r => r.Snapshots)}");
        Console.WriteLine($"usual: {usual.Sum(r => r.Elections)} leaders, {usual.Sum(r => r.Commits)} commits, {usual.Sum(r => r.ReadsChecked)} reads, " +
            $"{usual.Sum(r => r.Snapshots)} snapshots taken, {usual.Sum(r => r.SnapshotsInstalled)} sent, {usual.Sum(r => r.ConfigurationsCommitted)} configurations, {usual.Sum(r => r.Events)} events");
        Console.WriteLine($"lease: {lease.Sum(r => r.LeaseReads)} lease reads of {lease.Sum(r => r.ReadsChecked)}");
        Console.WriteLine($"witness: {witness.Sum(r => r.WitnessLeaders)} times a witness led, of {witness.Sum(r => r.Elections)}");
        await Assert.That(usual.Sum(r => r.SnapshotsInstalled)).IsGreaterThan(10);
        await Assert.That(usual.Sum(r => r.ConfigurationsCommitted)).IsGreaterThan(60);
        await Assert.That(lease.Sum(r => r.LeaseReads)).IsGreaterThan(100);
        await Assert.That(witness.Sum(r => r.WitnessLeaders)).IsGreaterThan(0);
        await Assert.That(aside.Sum(r => r.SnapshotsWhileWritten)).IsGreaterThan(50);
    }

    [Test]
    public async Task A_run_does_real_work()
    {
        var run = new RaftSimulation(7).Run();
        await Assert.That(run.Commits).IsGreaterThan(50);
        await Assert.That(run.WritesAcked).IsGreaterThan(10);
        await Assert.That(run.ReadsChecked).IsGreaterThan(3);
        await Assert.That(run.Elections).IsGreaterThan(1);
    }
    [Test]
    public async Task Machines_move_by_compare_and_set_through_every_kind_of_trouble()
    {
        // change-check.md, Q539: movers read where a member has each machine, perhaps behind, and propose moves that
        // take only if the machine is still there; every member must agree on each result, and no two moves may be
        // committed from the same version.
        var committed = 0;
        var conflicts = 0;
        var failures = new List<string>();
        for (var seed = First; seed < First + Seeds(60); seed++)
        {
            try
            {
                var run = new RaftSimulation(seed, new SimulationOptions { Clients = 1, Movers = 4 }).Run();
                committed += run.Moves.Committed;
                conflicts += run.Moves.Conflicts;
            }
            catch (SimulationFailure failure)
            {
                failures.Add(failure.Message);
                if (failures.Count >= 5)
                    break;
            }
        }
        await Assert.That(failures).IsEmpty().Because(string.Join("\n\n", failures));
        await Assert.That(committed).IsGreaterThan(600);
        await Assert.That(conflicts).IsGreaterThan(10);
        Console.WriteLine($"{committed} moves committed, {conflicts} found stale and worked out again");
    }
}

/// <summary>Shows the simulation can fail: hosts and nodes broken on purpose must be caught within a few hundred seeds.</summary>
public class RaftSimulationCatchesTests
{
    private static async Task<string?> FirstFailure(int seeds, SimulationOptions options)
    {
        for (var seed = 1; seed <= seeds; seed++)
        {
            try
            {
                new RaftSimulation(seed, options).Run();
            }
            catch (SimulationFailure failure)
            {
                return failure.Message;
            }
        }
        await Task.CompletedTask;
        return null;
    }

    [Test]
    public async Task A_host_that_sends_before_it_saves_is_caught()
    {
        var failure = await FirstFailure(400, new SimulationOptions { SendBeforeSaving = true, MembershipChanges = false, Partitions = false, TroubleEveryMs = 150, MaxSyncMs = 60, MaxDownMs = 300, Drop = 0, CheckLiveness = false });
        await Assert.That(failure).IsNotNull();
        Console.WriteLine(failure);
    }

}

/// <summary>
/// Standby over the simulation (standby.md): the leader runs the pipeline and streams frames stamped with its term; the
/// other voters follow, fence off deposed leaders, and catch up from the log or a snapshot, through crashes, partitions,
/// membership changes and handovers.
/// </summary>
public class StandbySimulationTests
{
    private static int Seeds(int usual) =>
        int.TryParse(Environment.GetEnvironmentVariable("RAFT_SEEDS"), out var seeds) && seeds > 0 ? seeds : usual;

    [Test]
    public async Task Standby_fails_over_and_fences_through_every_kind_of_trouble()
    {
        var failures = new List<string>();
        long written = 0, applied = 0;
        int snapshots = 0, fenced = 0, stopped = 0, terms = 0, stuck = 0;
        var first = int.TryParse(Environment.GetEnvironmentVariable("RAFT_FIRST_SEED"), out var from) ? from : 1;
        for (var seed = first; seed < first + Seeds(150); seed++)
        {
            try
            {
                var run = new RaftSimulation(seed, new SimulationOptions { Standby = true, Clients = 1, Witness = seed % 3 == 0, Members = seed % 2 == 0 ? 5 : 3 }).Run();
                var standby = run.Standby!;
                (written, applied, snapshots, fenced, stopped, terms) =
                    (written + standby.Written, applied + standby.Applied, snapshots + standby.Snapshots, fenced + standby.Fenced, stopped + standby.StoppedByFence, terms + standby.Terms);
                stuck += standby.RaftStuck;
            }
            catch (SimulationFailure failure)
            {
                failures.Add(failure.Message);
                if (failures.Count >= 5)
                    break;
            }
        }
        await Assert.That(failures).IsEmpty().Because(string.Join("\n\n", failures));
        Console.WriteLine($"{written} frames written, {applied} applied by followers, {snapshots} snapshots, {terms} terms run in, {fenced} frames fenced off, {stopped} leaders stopped by the fence, {stuck} voters left ignoring a leader they didn't know of");
        await Assert.That(terms).IsGreaterThan(300).Because("it fails over many times");
        await Assert.That(snapshots).IsGreaterThan(50);
        await Assert.That(fenced).IsGreaterThan(0).Because("deposed leaders' frames reach followers that know of a newer term");
    }

    [Test]
    public async Task A_follower_without_the_fence_is_caught()
    {
        var failure = await FirstFailure(300, new SimulationOptions { Standby = true, UnsafeNoFence = true, Clients = 1 });
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!).Contains("when its own Raft was in term");
    }

    [Test]
    public async Task A_leader_that_catches_up_by_sequence_number_alone_is_caught()
    {
        var failure = await FirstFailure(300, new SimulationOptions { Standby = true, UnsafeCatchUpBySequence = true, Clients = 1 });
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!).Contains("standby:");
    }

    private static async Task<string?> FirstFailure(int seeds, SimulationOptions options)
    {
        for (var seed = 1; seed <= seeds; seed++)
        {
            try
            {
                new RaftSimulation(seed, options).Run();
            }
            catch (SimulationFailure failure)
            {
                Console.WriteLine($"caught at seed {seed}");
                return failure.Message;
            }
        }
        await Task.CompletedTask;
        return null;
    }
}

/// <summary>
/// Merging over the simulation (merging.md): every member writes counters and latest values and sends the others what
/// changed, through crashes, partitions, members joining and leaving, and handovers; once it's over, every member has
/// the same state, nothing counted is lost, and each key has one owner.
/// </summary>
public class MergeSimulationTests
{
    private static int Seeds(int usual) =>
        int.TryParse(Environment.GetEnvironmentVariable("RAFT_SEEDS"), out var seeds) && seeds > 0 ? seeds : usual;

    [Test]
    public async Task Members_converge_through_joins_leaves_crashes_and_partitions()
    {
        var failures = new List<string>();
        long writes = 0, merges = 0, moved = 0;
        int changes = 0, configurations = 0;
        var first = int.TryParse(Environment.GetEnvironmentVariable("RAFT_FIRST_SEED"), out var from) ? from : 1;
        for (var seed = first; seed < first + Seeds(150); seed++)
        {
            try
            {
                var run = new RaftSimulation(seed, new SimulationOptions { Merge = true, Clients = 1, Witness = seed % 3 == 0, Members = seed % 2 == 0 ? 5 : 3 }).Run();
                var merge = run.Merge!;
                (writes, merges, moved, changes, configurations) =
                    (writes + merge.Writes, merges + merge.Merges, moved + merge.KeysMoved, changes + merge.OwnerChanges, configurations + run.ConfigurationsCommitted);
            }
            catch (SimulationFailure failure)
            {
                failures.Add(failure.Message);
                if (failures.Count >= 5)
                    break;
            }
        }
        await Assert.That(failures).IsEmpty().Because(string.Join("\n\n", failures));
        Console.WriteLine($"{writes} writes, {merges} deltas merged, {configurations} configurations committed, {changes} changes of voters seen by members, {moved} keys moved in them");
        await Assert.That(changes).IsGreaterThan(100).Because("members join and leave");
        await Assert.That(moved).IsGreaterThan(1000);
    }
}

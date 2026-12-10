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
        Console.WriteLine($"usual: {usual.Sum(r => r.Elections)} leaders, {usual.Sum(r => r.Commits)} commits, {usual.Sum(r => r.ReadsChecked)} reads, " +
            $"{usual.Sum(r => r.Snapshots)} snapshots taken, {usual.Sum(r => r.SnapshotsInstalled)} sent, {usual.Sum(r => r.ConfigurationsCommitted)} configurations, {usual.Sum(r => r.Events)} events");
        Console.WriteLine($"lease: {lease.Sum(r => r.LeaseReads)} lease reads of {lease.Sum(r => r.ReadsChecked)}");
        Console.WriteLine($"witness: {witness.Sum(r => r.WitnessLeaders)} times a witness led, of {witness.Sum(r => r.Elections)}");
        await Assert.That(usual.Sum(r => r.SnapshotsInstalled)).IsGreaterThan(10);
        await Assert.That(usual.Sum(r => r.ConfigurationsCommitted)).IsGreaterThan(60);
        await Assert.That(lease.Sum(r => r.LeaseReads)).IsGreaterThan(100);
        await Assert.That(witness.Sum(r => r.WitnessLeaders)).IsGreaterThan(0);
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

using System.Globalization;
using Meep2.Daemon;
using Meep2.Tests.Support;
using static Meep2.Tests.Raft.RaftDaemonTests;

namespace Meep2.Tests.Raft;

/// <summary>
/// Standby with real daemons in this process (standby.md): the group's leader runs a standby pipeline, the other voter
/// follows its state over meep://, and the pipeline moves with leadership, carrying on from where it was.
/// </summary>
[NotInParallel(nameof(RaftDaemonTests))]
public sealed class StandbyDaemonTests
{
    private const string Ticker = """
        defaults
            standby = on
            state-flush = 50ms
        Interval 30ms
            Enumerate "Primes"
                WriteLine "{msg.Index}"
        """;

    private static List<long> Indexes(DaemonLab lab) =>
        [.. lab.Output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => long.Parse(line, CultureInfo.InvariantCulture))];

    // a leads, b is a voter and c a witness; all three load the ticker.
    private static async Task<Trio> GroupAsync(string text = Ticker)
    {
        var group = await Trio.StartAsync();
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[2]}", Witness: true), group.Token);
        await Until(async () => (await b.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id && (await c.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, group.Logs);
        foreach (var lab in group.Labs)
            await lab.Daemon.StartPipelineAsync(lab.Write("ticker.meep", text));
        return group;
    }

    private static async Task<bool> FollowsAsync(DaemonLab leader, DaemonLab follower, CancellationToken token)
    {
        var status = await leader.Client.RaftStatusAsync(token);
        return status.Standby.SingleOrDefault(s => s.Pipeline == "ticker") is { State: "active" } ticker
            && ticker.Followers.Any(f => f.Member == follower.Daemon.Id && f.Behind is < 5);
    }

    [Test]
    public async Task A_standby_pipeline_moves_to_the_follower_when_its_daemon_stops_and_carries_on_from_where_it_was()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync();
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);

        await Until(() => Task.FromResult(Indexes(a).Count >= 20), group.Logs);
        await Until(() => FollowsAsync(a, b, group.Token), group.Logs);
        var listed = (await b.Client.ListAsync(group.Token)).Single(p => p.Name == "ticker");
        await Assert.That(listed.State).IsEqualTo("standby");
        await Assert.That(listed.Reason).Contains("following 127.0.0.1");
        var witness = (await c.Client.ListAsync(group.Token)).Single(p => p.Name == "ticker");
        await Assert.That(witness.Reason).Contains("witness");
        var shown = await b.Client.StateAsync("ticker", cancellationToken: group.Token);
        await Assert.That(shown.Standby?.State).IsEqualTo("following");
        await Assert.That(shown.Containers.Select(x => x.Verb)).Contains("Enumerate").Because("b's folder follows a's");

        // a stops: it hands leadership to b, which has its last frames, so b carries on from the next item.
        await a.Daemon.StopAsync();
        await Until(() => Task.FromResult(Indexes(b).Count >= 5), group.Logs);
        var last = Indexes(a)[^1];
        await Assert.That(Indexes(b)[0]).IsEqualTo(last + 1).Because($"{group.Logs()}\na: {a.Output}\nb: {b.Output}");
        await Assert.That(a.Log.ToString()).Contains("has their last frames");
        await Assert.That(Indexes(c)).IsEmpty().Because("a witness never runs it");
        await Assert.That((await b.Client.ListAsync(group.Token)).Single(p => p.Name == "ticker").State).IsEqualTo("running");
    }

    // Two that remember where they are: Shared is cleared for the other daemons, and what reaches Mine is marked from the
    // tenth tick on.
    private const string Marked = """
        defaults
            standby = on
            state-flush = 50ms
        Interval 30ms
            Mark compromising where msg.Count >= 10
                Enumerate "Primes" @clear=compromising as Shared
                    Where true
                Enumerate "Countries" as Mine
                    Where true
        """;

    [Test]
    public async Task A_follower_forgets_the_state_of_a_module_whose_messages_its_line_doesnt_clear_for_it()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync(Marked);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        async Task<List<string>> KeptBy(DaemonLab lab) =>
            [.. (await lab.Client.StateAsync("ticker", cancellationToken: group.Token)).Containers.Where(c => c.Verb == "Enumerate").Select(c => $"{c.Module} {c.Sensitivity}")];

        await Until(() => Task.FromResult(a.Log.ToString().Contains("no longer copied to the group's other daemons", StringComparison.Ordinal)), group.Logs);
        await Until(async () => (await KeptBy(b)) is ["3 compromising"], group.Logs);
        await Until(() => FollowsAsync(a, b, group.Token), group.Logs);
        await Assert.That(await KeptBy(a)).IsEquivalentTo(["3 compromising", "5 compromising"]).Because("the daemon that runs it keeps it all");
        await Assert.That(await KeptBy(b)).IsEquivalentTo(["3 compromising"]);
    }

    [Test]
    public async Task Handing_leadership_back_and_forth_moves_the_pipeline_without_losing_an_item()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync();
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await Until(() => Task.FromResult(Indexes(a).Count >= 10), group.Logs);
        await Until(() => FollowsAsync(a, b, group.Token), group.Logs);

        var toB = await a.Client.RaftLeadAsync(b.Daemon.Id, group.Token);
        await Assert.That(string.Join("\n", toB.Steps)).Contains("has their last frames").Because(group.Logs());
        await Until(() => Task.FromResult(Indexes(b).Count >= 10), group.Logs);
        await Until(() => FollowsAsync(b, a, group.Token), group.Logs);
        var fromA = Indexes(a);

        var toA = await b.Client.RaftLeadAsync(a.Daemon.Id, group.Token);
        await Assert.That(string.Join("\n", toA.Steps)).Contains("has their last frames").Because(group.Logs());
        await Until(() => Task.FromResult(Indexes(a).Count >= fromA.Count + 5), group.Logs);

        // Every item once, in order, across the three runs.
        var fromB = Indexes(b);
        var again = Indexes(a).Skip(fromA.Count).ToList();
        List<long> all = [.. fromA, .. fromB, .. again.Take(5)];
        await Assert.That(all).IsEquivalentTo(Enumerable.Range((int)all[0], all.Count).Select(i => (long)i), TUnit.Assertions.Enums.CollectionOrdering.Matching)
            .Because($"{group.Logs()}\na: {a.Output}\nb: {b.Output}");
    }

    [Test]
    public async Task A_follower_starts_again_from_the_leader_when_a_change_moves_its_modules_and_has_what_was_taken_out()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync();
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await Until(() => Task.FromResult(Indexes(a).Count >= 10), group.Logs);
        await Until(() => FollowsAsync(a, b, group.Token), group.Logs);

        // A module above, so every number moves, and WriteLine's Enumerate is one of two; then the other goes again.
        var ticker = Ticker[Ticker.IndexOf("Interval", StringComparison.Ordinal)..];
        var defaults = Ticker[..Ticker.IndexOf("Interval", StringComparison.Ordinal)];
        foreach (var text in new[] { $"{defaults}Interval 30ms\n    Enumerate \"US States\"\n{ticker}", $"{defaults}Interval 30ms\n    Where false\n{ticker}" })
        {
            foreach (var lab in new[] { a, b })
            {
                lab.Write("ticker.meep", text);
                await lab.Client.ReloadAsync("ticker", cancellationToken: group.Token);
            }
            await Task.Delay(300, group.Token);
        }
        await Until(() => FollowsAsync(a, b, group.Token), group.Logs);
        var state = await b.Client.StateAsync("ticker", cancellationToken: group.Token);
        await Assert.That(state.Containers.Single(c => c.Verb == "Enumerate").Module).IsEqualTo(4).Because(group.Logs());
        await Assert.That(state.SetAside.Single().Containers.Single().Verb).IsEqualTo("Enumerate");

        await a.Daemon.StopAsync();
        await Until(() => Task.FromResult(Indexes(b).Count >= 5), group.Logs);
        await Assert.That(Indexes(b)[0]).IsEqualTo(Indexes(a)[^1] + 1).Because(group.Logs());
    }
}

using System.Text.Json;
using Meep2.Daemon;
using Meep2.Tests.Support;
using static Meep2.Tests.Raft.RaftDaemonTests;

namespace Meep2.Tests.Raft;

/// <summary>
/// Merging with real daemons in this process (merging.md): three voters run the same pipeline that says merge = on;
/// what each learns adds up on all three, so Classify gives the same answer everywhere, and an Expect reports each key
/// missing once, from its owner.
/// </summary>
[NotInParallel(nameof(RaftDaemonTests))]
public sealed class MergeDaemonTests
{
    private const string Topics = """
        defaults
            merge = on
            state-flush = 50ms
        Interval 1h @state=none
            Where msg is not Tick
                Learn "topics" class=msg.Topic text=msg.Text as Teacher
        Interval 1h @state=none
            Where msg is not Tick
                Classify "topics" text=msg.Text min-training=3 as Judge
                    WriteLine "{msg.Class} {msg.Score}"
        """;

    // a leads; b and c are voters, so all three own keys.
    private static async Task<Trio> GroupAsync(string name, string text)
    {
        var group = await Trio.StartAsync();
        try
        {
            await FormAsync(group, name, text);
            return group;
        }
        catch
        {
            await group.DisposeAsync();
            throw;
        }
    }


    private static async Task FormAsync(Trio group, string name, string text)
    {
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[2]}", Witness: false), group.Token);
        await Until(async () => (await b.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id && (await c.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, group.Logs);
        // A second apart, as on machines started by hand: an Expect's listed keys are expected from when each started.
        foreach (var lab in group.Labs)
        {
            await lab.Daemon.StartPipelineAsync(lab.Write($"{name}.meep", text));
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        foreach (var lab in group.Labs)
            await Until(() => MergingWithAllAsync(lab, name, group.Token), () => $"{group.Logs()}\n{MergeStatusText(group, name)}");
    }

    private static string MergeStatusText(Trio group, string pipeline) =>
        string.Join("\n", group.Labs.Select(lab =>
        {
            try
            {
                var status = lab.Client.RaftStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
                return JsonSerializer.Serialize(status.Merging);
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }));

    private static async Task<bool> MergingWithAllAsync(DaemonLab lab, string pipeline, CancellationToken token)
    {
        var status = await lab.Client.RaftStatusAsync(token);
        return status.Merging.SingleOrDefault(m => m.Pipeline == pipeline) is { } merging && merging.Peers.Count == 2 && merging.Peers.All(p => p.Connected);
    }

    // How many documents each class has, as a daemon's saved state holds the tree's counters.
    private static async Task<Dictionary<string, long>> DocumentsAsync(DaemonLab lab, CancellationToken token)
    {
        var state = await lab.Client.StateAsync("topics", entries: true, cancellationToken: token);
        var tree = state.Containers.SingleOrDefault(c => c.Verb == "Pipeline" && c.Name == "tree:topics");
        var documents = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in tree?.Entries ?? [])
        {
            if (!entry.Key.EndsWith('\u001F'))
                continue;
            documents[entry.Key.TrimEnd('\u001F')] = entry.Value.EnumerateArray().Sum(part => part[1].GetInt64() - part[2].GetInt64());
        }
        return documents;
    }

    private static Task TeachAsync(DaemonLab lab, string topic, string text) =>
        lab.Client.InjectAsync("topics", "Teacher", JsonSerializer.Serialize(new { Topic = topic, Text = text }), json: true);

    [Test]
    public async Task Bayes_counts_learned_on_each_daemon_merge_and_Classify_answers_the_same_everywhere()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync("topics", Topics);
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);

        for (var i = 0; i < 5; i++)
            await TeachAsync(a, "Science", $"atoms molecules experiment laboratory {i}");
        for (var i = 0; i < 5; i++)
            await TeachAsync(b, "Cooking", $"recipe oven flour butter {i}");
        for (var i = 0; i < 3; i++)
            await TeachAsync(c, "Science", $"physics experiment energy {i}");
        for (var i = 0; i < 2; i++)
            await TeachAsync(c, "Cooking", $"recipe sauce garlic {i}");

        foreach (var lab in group.Labs)
        {
            await Until(async () => await DocumentsAsync(lab, group.Token) is { } docs && docs.GetValueOrDefault("Science") == 8 && docs.GetValueOrDefault("Cooking") == 7,
                () => $"{group.Logs()}\n{string.Join("\n", group.Labs.Select(l => string.Join(", ", DocumentsAsync(l, group.Token).Result.Select(d => $"{d.Key}={d.Value}"))))}");
        }

        foreach (var lab in group.Labs)
            await lab.Client.InjectAsync("topics", "Judge", JsonSerializer.Serialize(new { Text = "an experiment with flour and energy" }), json: true);
        await Until(() => Task.FromResult(group.Labs.All(l => l.Output.ToString().Trim().Length > 0)), group.Logs);
        var answers = group.Labs.Select(l => l.Output.ToString().Trim()).ToList();
        await Assert.That(answers.Distinct().Count()).IsEqualTo(1).Because(string.Join(" | ", answers));
        await Assert.That(answers[0]).StartsWith("Science");

        var shown = await a.Client.StateAsync("topics", cancellationToken: group.Token);
        var tree = shown.Containers.Single(x => x.Name == "tree:topics");
        await Assert.That(tree.Kind).IsEqualTo("counters");
        await Assert.That(tree.Writers).IsEqualTo(3);
        await Assert.That(shown.Merging?.Peers.Count).IsEqualTo(2);
        var listed = (await b.Client.ListAsync(group.Token)).Single(p => p.Name == "topics");
        await Assert.That(listed.Reason ?? "").Contains("merging with");
    }

    private const string Heartbeats = """
        defaults
            merge = on
            state-flush = 50ms
        Interval 1h @state=none
            Where msg is not Tick
                Expect by msg.Text every=1500ms keys="bed-1, bed-2, bed-3, bed-4, bed-5, bed-6, bed-7, bed-8, bed-9, bed-10, bed-11, bed-12" as Watcher
                    Where msg is Missing
                        WriteLine "missing {msg.Key}"
                    Where msg is Late
                        WriteLine "late {msg.Key}"
        """;

    [Test]
    public async Task An_Expect_reports_each_key_missing_once_from_its_owner()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync("heartbeats", Heartbeats);

        // bed-1 is seen on b only; the rest are never seen. Every key is reported, and each by one daemon only: its
        // owner. (bed-1 may be reported more than once, missing, late and missing again, but always from the same daemon.)
        await group.Labs[1].Client.InjectAsync("heartbeats", "Watcher", "bed-1");
        List<(int Daemon, string Key)> Said(string kind) =>
            [.. group.Labs.SelectMany((l, i) => l.Output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith(kind + " ", StringComparison.Ordinal)).Select(line => (i, line[(kind.Length + 1)..])))];
        List<(int Daemon, string Key)> Reported() => Said("missing");
        string Shown() => string.Join(", ", Reported().Select(r => $"{r.Key}@{r.Daemon}"));
        await Until(() => Task.FromResult(Reported().Select(r => r.Key).Distinct().Count() >= 12), () => $"{group.Logs()}\n{Shown()}");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        var reported = Reported();
        await Assert.That(reported.Select(r => r.Key).Distinct().Count()).IsEqualTo(12).Because(Shown());
        await Assert.That(reported.GroupBy(r => r.Key).All(key => key.Select(r => r.Daemon).Distinct().Count() == 1)).IsTrue().Because($"each key is reported by its owner alone: {Shown()}");
        await Assert.That(reported.Where(r => r.Key != "bed-1").Count()).IsEqualTo(11).Because(Shown());
        await Assert.That(reported.Select(r => r.Daemon).Distinct().Count()).IsGreaterThan(1).Because("the keys are spread over the voters");

        // Every key turns up, all on a: each is said to be late once, by the daemon that said it was missing, whichever
        // daemon saw it. (bed-1 may have been seen already, so it's left out.)
        var missingFrom = reported.Where(r => r.Key != "bed-1").ToDictionary(r => r.Key, r => r.Daemon);
        foreach (var key in missingFrom.Keys)
            await group.Labs[0].Client.InjectAsync("heartbeats", "Watcher", key);
        string Lates() => string.Join(", ", Said("late").Select(r => $"{r.Key}@{r.Daemon}"));
        await Until(() => Task.FromResult(Said("late").Where(r => r.Key != "bed-1").Select(r => r.Key).Distinct().Count() == missingFrom.Count), () => $"{group.Logs()}\nmissing: {Shown()}\nlate: {Lates()}");
        await Task.Delay(TimeSpan.FromSeconds(0.5));
        var lates = Said("late").Where(r => r.Key != "bed-1").ToList();
        await Assert.That(lates.Count).IsEqualTo(missingFrom.Count).Because(Lates());
        await Assert.That(lates.All(r => missingFrom[r.Key] == r.Daemon)).IsTrue().Because($"missing: {Shown()}; late: {Lates()}");

        var shown = await group.Labs[0].Client.StateAsync("heartbeats", cancellationToken: group.Token);
        var keys = shown.Containers.Single(x => x.Verb == "Expect");
        await Assert.That(keys.Kind).IsEqualTo("latest");
        var owned = 0;
        foreach (var lab in group.Labs)
            owned += (await lab.Client.StateAsync("heartbeats", cancellationToken: group.Token)).Containers.Single(x => x.Verb == "Expect").OwnedHere ?? 0;
        await Assert.That(owned).IsEqualTo(12);
    }

    private const string Watchers = """
        defaults
            merge = on
            state-flush = 50ms
        Interval 1h @state=none
            Where msg is not Tick
                Expect by msg.Text every=1h as Watcher
                    Where false
        """;

    // Another Expect above, so Watcher's number moves, and Newcomer has the number Watcher had.
    private const string TwoWatchers = """
        defaults
            merge = on
            state-flush = 50ms
        Interval 1h @state=none
            Where msg is not Tick
                Expect by msg.Text every=1h as Newcomer
                    Where false
                Expect by msg.Text every=1h as Watcher
                    Where false
        """;

    // The keys the Expect with a number holds on a daemon, as its saved state has them.
    private static async Task<string> KeysAsync(DaemonLab lab, int module, CancellationToken token)
    {
        var state = await lab.Client.StateAsync("watchers", entries: true, cancellationToken: token);
        var keys = state.Containers.SingleOrDefault(c => c.Verb == "Expect" && c.Module == module)?.Entries ?? [];
        return string.Join(",", keys.Select(e => e.Key).Order(StringComparer.Ordinal));
    }

    private static async Task<string> KeysTextAsync(Trio group) =>
        string.Join("\n", await Task.WhenAll(group.Labs.Select(async lab =>
            $"#3: {await KeysAsync(lab, 3, CancellationToken.None)}; #5: {await KeysAsync(lab, 5, CancellationToken.None)}")));

    private static async Task<bool> MergingWithAsync(DaemonLab lab, DaemonLab other, CancellationToken token) =>
        (await lab.Client.RaftStatusAsync(token)).Merging.Single(m => m.Pipeline == "watchers").Peers.Single(p => p.Member == other.Daemon.Id).Connected;

    private static async Task<string?> ProblemAsync(DaemonLab lab, DaemonLab other, CancellationToken token) =>
        (await lab.Client.RaftStatusAsync(token)).Merging.Single(m => m.Pipeline == "watchers").Peers.Single(p => p.Member == other.Daemon.Id).Problem;

    [Test]
    public async Task A_live_change_of_text_stops_merging_with_members_on_the_old_text_and_starts_with_those_on_the_new()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await GroupAsync("watchers", Watchers);
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);
        string Shown() => $"{group.Logs()}\n{KeysTextAsync(group).Result}\n{MergeStatusText(group, "watchers")}";
        await b.Client.InjectAsync("watchers", "Watcher", "before");
        await Until(async () => (await KeysAsync(a, 3, group.Token)).Contains("before", StringComparison.Ordinal), Shown);

        // a changes as it runs: its Watcher is now #5, and #3 is another module, while b and c still run the old text.
        a.Write("watchers.meep", TwoWatchers);
        await Assert.That((await a.Client.ReloadAsync("watchers", cancellationToken: group.Token)).Applied).IsTrue();
        await b.Client.InjectAsync("watchers", "Watcher", "during");
        await Until(async () => (await KeysAsync(c, 3, group.Token)).Contains("during", StringComparison.Ordinal), Shown); // b and c still merge
        await a.Client.InjectAsync("watchers", "Newcomer", "new");
        foreach (var (one, other) in new[] { (a, b), (a, c), (b, a), (c, a) })
            await Until(async () => (await ProblemAsync(one, other, group.Token))?.Contains("another text", StringComparison.Ordinal) == true, Shown);
        await Assert.That(await KeysAsync(a, 3, group.Token)).IsEqualTo("new").Because($"what b's Watcher saw isn't Newcomer's\n{Shown()}");
        await Assert.That(await KeysAsync(a, 5, group.Token)).IsEqualTo("before").Because(Shown());
        await Assert.That(await KeysAsync(b, 3, group.Token)).IsEqualTo("before,during").Because($"what a's Newcomer saw isn't Watcher's\n{Shown()}");

        // c starts afresh with the new text, which a runs by now.
        await c.Client.StopAsync("watchers", group.Token);
        await c.Daemon.StartPipelineAsync(c.Write("watchers.meep", TwoWatchers));
        await Until(async () => await MergingWithAsync(a, c, group.Token) && await MergingWithAsync(c, a, group.Token), Shown);

        // Once b changes too, they all merge again, and nothing b saw meanwhile is lost.
        b.Write("watchers.meep", TwoWatchers);
        await Assert.That((await b.Client.ReloadAsync("watchers", cancellationToken: group.Token)).Applied).IsTrue();
        foreach (var lab in group.Labs)
        {
            await Until(() => MergingWithAllAsync(lab, "watchers", group.Token), Shown);
            await Until(async () => await KeysAsync(lab, 3, group.Token) == "new" && await KeysAsync(lab, 5, group.Token) == "before,during", Shown);
        }
    }
}

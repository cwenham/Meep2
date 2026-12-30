using Meep2.Daemon;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The daemon's pipelines keep their state, and <c>GET</c> and <c>DELETE /pipelines/&lt;name&gt;/state</c> show and clear
/// it, with <c>meep.state.read</c> and <c>.write</c> for clients with credentials (state-store.md).
/// </summary>
public sealed class StateDaemonTests
{
    private const string Ticker = """
        Interval 20ms
            Enumerate "Countries"
                WriteLine "{msg.Index}"
        """;

    // Where Enumerate has got to, or -1 if it hasn't saved its place yet, or had a message, as just after a start.
    private static async Task<long> PlaceAsync(DaemonClient client, string name)
    {
        var state = await client.StateAsync(name, entries: true);
        return state.Containers.SingleOrDefault(c => c.Verb == "Enumerate")?.Entries is [var entry] ? entry.Value.GetInt64() : -1;
    }

    [Test]
    public async Task A_daemon_pipeline_keeps_its_state_over_a_stop_and_start_and_clearing_starts_it_afresh()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        await Wait.Until(async () => await PlaceAsync(lab.Client, "ticker") >= 5);
        await lab.Client.StopAsync("ticker");

        var stopped = await lab.Client.StateAsync("ticker");
        await Assert.That(stopped.Running).IsFalse();
        await Assert.That(stopped.Containers.Select(c => c.Verb)).IsEquivalentTo(["Interval", "Enumerate"]);
        var place = await PlaceAsync(lab.Client, "ticker");

        await lab.Client.StartAsync(file);
        await Wait.Until(async () => await PlaceAsync(lab.Client, "ticker") > place);
        await Assert.That(lab.Output.ToString()).Contains($"\n{place}\n"); // carried on from where it was

        var cleared = await lab.Client.ClearStateAsync("ticker", "Enumerate");
        await Assert.That(cleared.Restarted).IsTrue();
        await Assert.That(cleared.Forgotten).IsEquivalentTo(["Enumerate.Enumerate #2 next"]);
        await Wait.Until(async () => (await lab.Client.ListAsync()).Any(p => p.Name == "ticker" && p.State == "running"));
        // It counts from the start again, so an early number is written a second time. Its place soon passes where it
        // was, too soon to catch it lower on a busy computer.
        await Wait.Until(() => ("\n" + lab.Output).Split("\n1\n").Length > 2);
    }

    [Test]
    public async Task Showing_a_pipeline_that_never_saved_anything_says_so()
    {
        await using var lab = await DaemonLab.StartAsync();
        var missing = await Assert.That(async () => { await lab.Client.StateAsync("nothing"); }).Throws<DaemonException>();
        await Assert.That(missing!.Status).IsEqualTo(404);
        var module = await Assert.That(async () => { await lab.Client.ClearStateAsync("nothing", "7"); }).Throws<DaemonException>();
        await Assert.That(module!.Status).IsEqualTo(404);
    }

    [Test]
    public async Task A_client_needs_the_state_permissions_for_the_pipeline()
    {
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        using var credentials = await ClientCredentials.InAsync(lab.Home);
        await lab.Daemon.StartAsync();
        await lab.Client.StartAsync(lab.Write("ticker.meep", Ticker));
        await Wait.Until(async () => await PlaceAsync(lab.Client, "ticker") >= 1);

        var (reader, _) = await credentials.IssueAsync("reader", "meep.state.read:ticker");
        var (other, _) = await credentials.IssueAsync("other", "meep.state.read:greenhouse", "meep.state.write:greenhouse");
        using var readerClient = new DaemonClient(credentials.Connect(lab.Options.Socket, reader));
        using var otherClient = new DaemonClient(credentials.Connect(lab.Options.Socket, other));

        var shown = await readerClient.StateAsync("ticker");
        var write = await Assert.That(async () => { await readerClient.ClearStateAsync("ticker"); }).Throws<DaemonException>();
        var read = await Assert.That(async () => { await otherClient.StateAsync("ticker"); }).Throws<DaemonException>();

        await Assert.That(shown.Containers).IsNotEmpty();
        await Assert.That(write!.Status).IsEqualTo(403);
        await Assert.That(write.Message).Contains("meep.state.write");
        await Assert.That(read!.Status).IsEqualTo(403);
    }
}

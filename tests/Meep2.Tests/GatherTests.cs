using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Batch by fam.X: gathering back what came from each of a module's messages (gather.md).</summary>
public class GatherTests
{
    private static IReadOnlyList<Batched> Batches(TestRun run) => [.. run.At("Sink").OfType<Batched>()];

    private static string Errors(TestRun run) =>
        string.Join("\n", run.Received.Select(r => r.Message).OfType<ErrorMessage>().Concat(run.Unhandled).Select(e => e.Error));

    // The text of each item, for a batch of TextParts.
    private static string Texts(Batched batch) => string.Join(",", batch.Items.Cast<TextPart>().Select(p => p.Text));

    [Test]
    public async Task Each_messages_pieces_are_gathered_into_one_batch()
    {
        var text = ProseSource.Hold("one\ntwo\nthree");
        var run = await TestRun.Start($"""
            Prose "{text}" times=3
                Extract split=lines
                    Batch by fam.Prose
                        Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Errors(run)).IsEqualTo("");
        var batches = Batches(run);
        await Assert.That(batches.Count).IsEqualTo(3);
        foreach (var batch in batches)
        {
            await Assert.That(Texts(batch)).IsEqualTo("one,two,three");
            await Assert.That(batch.Items.Select(i => i.Fam["Prose"]).Distinct().Count()).IsEqualTo(1);
        }
        await Assert.That(batches.Select(b => b.Items[0].Fam["Prose"]).Distinct().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task A_batch_waits_for_a_slow_module_between()
    {
        var text = ProseSource.Hold(string.Join('\n', Enumerable.Range(0, 50)));
        var run = await TestRun.Start($"""
            Prose "{text}" times=2
                Extract split=lines
                    Dawdle
                        Batch by fam.Prose
                            Sink
            """);

        var batches = Batches(run);
        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That(batches.All(b => b.Count == 50)).IsTrue();
    }

    [Test]
    public async Task What_a_Where_drops_isnt_in_the_batch_but_the_batch_still_goes()
    {
        var text = ProseSource.Hold("keep 1\ndrop\nkeep 2\ndrop");
        var run = await TestRun.Start($"""
            Prose "{text}"
                Extract split=lines
                    Where msg.Text.StartsWith("keep")
                        Batch by fam.Prose
                            Sink
            """);

        await Assert.That(Batches(run).Select(Texts)).IsEquivalentTo(new[] { "keep 1,keep 2" });
    }

    [Test]
    public async Task A_message_nothing_reaches_the_batch_from_makes_no_batch()
    {
        var text = ProseSource.Hold("drop\ndrop");
        var run = await TestRun.Start($"""
            Prose "{text}"
                Extract split=lines
                    Where msg.Text == "keep"
                        Batch by fam.Prose
                            Sink
            """);

        await Assert.That(Batches(run)).IsEmpty();
    }

    [Test]
    public async Task Gathering_by_a_named_module_and_by_the_modules_own_name_alike()
    {
        var text = ProseSource.Hold("a,b");
        var run = await TestRun.Start($"""
            Prose "{text}" as Source
                Extract split=","
                    Batch by Source
                        Sink
            """);

        await Assert.That(Batches(run).Select(Texts)).IsEquivalentTo(new[] { "a,b" });
    }

    [Test]
    public async Task What_comes_out_of_a_batch_carries_its_origin()
    {
        var text = ProseSource.Hold("x\ny");
        var run = await TestRun.Start($"""
            Prose "{text}" as Chat
                Extract split=lines
                    Batch by fam.Chat
                        WriteLine "{"{"}msg.Count{"}"} from {"{"}fam.Chat.Text.Length{"}"} characters"
            """);

        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("2 from 3 characters");
    }

    [Test]
    public async Task Within_sends_what_has_come_and_what_comes_later_makes_another_batch()
    {
        var text = ProseSource.Hold("one\ntwo\nthree");
        var run = await TestRun.Start($"""
            Prose "{text}"
                Extract split=lines
                    Hold "two" for=1500ms
                        Batch by fam.Prose within=200ms
                            Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Batches(run).Select(Texts)).IsEquivalentTo(new[] { "one", "two,three" });
    }

    [Test]
    public async Task Within_doesnt_split_a_batch_that_finishes_in_time()
    {
        var text = ProseSource.Hold("one\ntwo\nthree");
        var run = await TestRun.Start($"""
            Prose "{text}" times=2
                Extract split=lines
                    Batch by fam.Prose within=10s
                        Sink
            """);

        await Assert.That(Batches(run).Select(Texts)).IsEquivalentTo(new[] { "one,two,three", "one,two,three" });
    }

    [Test]
    public async Task Gathering_what_comes_from_another_daemon_is_warned_of_at_load()
    {
        var run = await TestRun.Start("""
            + Prose "x" as Chat
            + Listen "meep:///Back"
            Batch by fam.Chat
                Sink
            """, run: false);

        await Assert.That(run.Diagnostics).Contains("can't count what goes to another daemon and comes back, as through Listen on line 2");
    }

    [Test]
    public async Task What_came_from_another_daemon_before_the_module_named_is_no_matter()
    {
        var run = await TestRun.Start("""
            Listen "meep:///There"
                Batch 2 as Round
                    Changed by msg.Count per fam.Round
                        Sink
            """, run: false);

        await Assert.That(run.Diagnostics).IsEqualTo("");
    }

    [Test]
    public async Task A_module_that_isnt_there_is_refused_at_load()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Batch by fam.Nowhere\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("There's no module called Nowhere");
    }

    [Test]
    public async Task By_takes_a_module_not_a_value()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Batch by msg.Text\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("takes fam and the name of a module, as in Batch by fam.Chat");
    }

    [Test]
    public async Task Batch_with_nothing_says_how_its_written()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Batch\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("Batch takes a size, as in Batch 100, a time, as in Batch within=1s, or the module to gather back by");
    }

    [Test]
    public async Task Batch_by_size_still_works()
    {
        var text = ProseSource.Hold("a,b,c,d");
        var run = await TestRun.Start($"""
            Prose "{text}"
                Extract split=","
                    Batch 2
                        Sink
            """);

        await Assert.That(Batches(run).Select(Texts)).IsEquivalentTo(new[] { "a,b", "c,d" });
    }
}

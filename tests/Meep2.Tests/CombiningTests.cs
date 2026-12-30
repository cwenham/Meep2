using System.Collections.Concurrent;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;
using Numbers = Meep2.Tests.Support.Numbers;

namespace Meep2.Tests;

/// <summary>Batch, Zip and Distribute, and what the runtime does for them: inputs, keeping and flushing (step 9).</summary>
public class CombiningTests
{
    private static long[] Counts(Batched batch) => [.. batch.Items.Cast<Tick>().Select(t => t.Count)];

    [Test]
    public async Task Batch_gathers_so_many_and_sends_the_rest_when_nothing_else_is_left()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=10
                Batch 4
                    Sink
            """);

        var batches = run.At("Sink").Cast<Batched>().ToList();
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(batches.Select(b => b.Count)).IsEquivalentTo([4, 4, 2]);
        await Assert.That(batches.SelectMany(Counts)).IsEquivalentTo(Enumerable.Range(1, 10).Select(i => (long)i));
        await Assert.That(batches[0].Parents.Count).IsEqualTo(4); // its items are its parents
    }

    [Test]
    public async Task Batch_within_sends_what_has_come_once_the_time_is_up()
    {
        // Ticks far apart for the time it takes, so a busy machine can't make a batch late enough to take in two.
        var run = await TestRun.Start("""
            Interval 400ms count=3
                Batch within=20ms
                    Sink
            """);

        await Assert.That(run.At("Sink").Cast<Batched>().Select(b => b.Count)).IsEquivalentTo([1, 1, 1]);
    }

    [Test]
    public async Task A_batch_keeps_its_items_leases_open_until_it_has_finished()
    {
        var lease = new TestLease();
        var seen = new ConcurrentQueue<bool>();
        var builder = new PipelineBuilder("batched");
        builder.Chain(
            builder.AddSource(() => new Leasing(lease, new Number(1), new Number(2), new Number(3))),
            builder.Add(() => new Batch(new BatchParameters { Size = 3 })),
            builder.Add(() => new Map<Batched>((_, _) => seen.Enqueue(!lease.IsClosed))));
        await using var pipeline = builder.Build();

        await Wait.For(pipeline.RunAsync());
        await Wait.For(lease.Closed);

        await Assert.That(seen.ToArray()).IsEquivalentTo([true]);
    }

    [Test]
    public async Task A_batch_saves_only_the_messages_it_holds_that_carry_no_lease()
    {
        using var temp = new TemporaryFolder();
        var lease = new TestLease();
        var state = new StateSettings { Folder = Path.Combine(temp.Path, "p"), Sync = false, Flush = TimeSpan.FromDays(1) };
        var builder = new PipelineBuilder("batched", PipelineOptions.Default with { State = state });
        var source = builder.AddSource(() => new LeasingThenWaiting(lease, new Number(1), new Number(2)));
        var batch = builder.Add(() => new Batch(new BatchParameters { Size = 10 }));
        builder.Chain(source, batch);
        await using var pipeline = builder.Build();
        var running = pipeline.RunAsync();

        var module = pipeline.Modules.Single(m => m.Verb == "Batch");
        await Wait.Until(() => pipeline.GetStats(module).Handled >= 3);
        await pipeline.FlushStateAsync();
        var saved = StateFolder.Read(state.Folder!);
        var held = saved.Containers.Single(c => c.Key.Name == "held").Value;

        await Assert.That(held.Count).IsEqualTo(1); // the Number(3) emitted without the lease
        pipeline.Stop();
        await Wait.For(running);
    }

    [Test]
    public async Task Zip_pairs_its_two_inputs_in_order()
    {
        var run = await TestRun.Start("""
            + Interval 5ms count=3 payload="a"
            + Interval 9ms count=3 payload="b"
            Zip
                Sink
            """);

        var pairs = run.At("Sink").Cast<Zipped>().ToList();
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(pairs.Select(p => $"{((Tick)p.Left).Payload}{((Tick)p.Left).Count}+{((Tick)p.Right).Payload}{((Tick)p.Right).Count}"))
            .IsEquivalentTo(["a1+b1", "a2+b2", "a3+b3"]);
        await Assert.That(pairs[0].Parents.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Zip_by_a_key_pairs_what_matches_and_reports_what_nothing_matched()
    {
        var run = await TestRun.Start("""
            + Interval 2ms count=4 payload="left"
            + Interval 5ms count=2 payload="right"
            Zip by msg.Count
                Sink
            """);

        var pairs = run.At("Sink").OfType<Zipped>().Select(p => ((Tick)p.Left).Count).Order().ToList();
        await Assert.That(pairs).IsEquivalentTo([1L, 2L]);
        var unmatched = run.At("Sink").OfType<ErrorMessage>().ToList(); // errors go on down the branch, as any do
        await Assert.That(unmatched.Count).IsEqualTo(2);
        await Assert.That(unmatched[0].Error).StartsWith("Nothing came on Zip's input 2 to pair with this message with the key ");
    }

    [Test]
    public async Task Zip_gives_up_on_a_message_past_its_limit_its_time_or_its_deadline()
    {
        // Interval sends its first message at once, so each first pair is made straight away, and the right's second
        // message comes 800ms later. By then the left's last has come, or given up. The clock moves on only once what
        // came before has been dealt with, so a busy machine changes nothing.
        static async Task<TestRun> Stepped(string text)
        {
            var time = new FakeTime();
            await using var running = TestRun.Begin(text, time: time);
            for (var step = 0; step < 10; step++)
            {
                await running.Quiet();
                time.Advance(TimeSpan.FromMilliseconds(80));
            }
            await Wait.For(running.Halted);
            return running.Run;
        }

        var runs = await Task.WhenAll(Stepped("""
            + Interval 80ms count=6 payload="left"
            + Interval 800ms count=2 payload="right"
            Zip limit=2
                Sink
            """), Stepped("""
            + Interval 80ms count=2 payload="left"
            + Interval 800ms count=2 payload="right"
            Zip within=300ms
                Sink
            """), Stepped("""
            + Interval 80ms count=2 payload="left" @expires=300ms
            + Interval 800ms count=2 payload="right"
            Zip
                Sink
            """));
        var (limited, timed, expiring) = (runs[0], runs[1], runs[2]);
        static string[] Errors(TestRun run) => [.. run.At("Sink").OfType<ErrorMessage>().Select(e => $"{e.Error} ({((Tick)e.Parents[0]).Count})")];
        static long[] Paired(TestRun run) => [.. run.At("Sink").OfType<Zipped>().Select(p => ((Tick)p.Left).Count)];

        await Assert.That(limited.Diagnostics + timed.Diagnostics + expiring.Diagnostics).IsEqualTo("");
        await Assert.That(Errors(limited)).IsEquivalentTo([
            "Nothing came on Zip's input 2 to pair with this message before 2 messages were waiting, Zip's limit. (2)",
            "Nothing came on Zip's input 2 to pair with this message before 2 messages were waiting, Zip's limit. (3)",
            "Nothing came on Zip's input 2 to pair with this message before 2 messages were waiting, Zip's limit. (4)",
            "Nothing came on Zip's input 2 to pair with this message. (6)", // when nothing else was left to do
        ]);
        await Assert.That(Paired(limited)).IsEquivalentTo([1L, 5L]); // the right's second takes the oldest still waiting
        await Assert.That(Errors(timed)).IsEquivalentTo([
            "Nothing came on Zip's input 2 to pair with this message within 300ms. (2)",
            "Nothing came on Zip's input 1 to pair with this message. (2)",
        ]);
        await Assert.That(Errors(expiring)).IsEquivalentTo([
            "Nothing came on Zip's input 2 to pair with this message before it expired. (2)",
            "Nothing came on Zip's input 1 to pair with this message. (2)",
        ]);
    }

    [Test]
    public async Task Distribute_spreads_messages_across_copies_and_keeps_order_per_key()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=30
                Distribute 3 by msg.Count % 3
                    Echo.Loud
                        Sink
            """);

        var pipeline = run.Result.Pipeline!;
        var echoes = pipeline.Modules.Where(m => m.Verb == "Echo").ToList();
        var ticks = run.At("Sink").Cast<Tick>().ToList();
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(echoes.Count).IsEqualTo(3);
        await Assert.That(ticks.Count).IsEqualTo(30);
        foreach (var key in new[] { 0, 1, 2 })
        {
            var sameKey = ticks.Where(t => t.Count % 3 == key).Select(t => t.Count).ToList();
            await Assert.That(sameKey).IsEquivalentTo(sameKey.Order().ToList()); // in order within a key
        }
    }

    [Test]
    public async Task A_named_module_in_a_branch_Distribute_copies_shares_its_name_with_its_copies()
    {
        // Q711: each copy is called Said, and fam.Said finds whichever copy a message came through.
        var run = await TestRun.Start("""
            Interval 1ms count=20
                Distribute 2 by msg.Count
                    Batch 2 as Said
                        Batch 1
                            Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        var named = run.Result.Pipeline!.Modules.Where(m => m.Name == "Said").ToList();
        var through = run.At("Sink").Select(m => m.Fam["Said"]?.EmittedBy?.Number).ToList();
        await Assert.That(named.Count).IsEqualTo(2);
        await Assert.That(through).IsNotEmpty();
        await Assert.That(through.All(n => n is not null)).IsTrue();
        await Assert.That(run.At("Sink").Select(m => m.EmittedBy!.Number).Distinct().Count()).IsEqualTo(2);
        await Assert.That(through.Distinct().Order().ToList()).IsEquivalentTo(named.Select(m => (int?)m.Number).Order().ToList());
    }

    [Test]
    public async Task A_builder_gives_a_name_to_one_module_unless_told_its_shared()
    {
        var builder = new PipelineBuilder("names");
        builder.AddSource(() => new Numbers(1), "Same");

        await Assert.That(() => builder.AddSource(() => new Numbers(2), "Same")).Throws<ArgumentException>().WithMessageContaining("already has a module called Same");
        var second = builder.Sharing("Same").AddSource(() => new Numbers(2), "Same");
        await Assert.That(second.Name).IsEqualTo("Same");
    }

    [Test]
    [Arguments("const N = 3\nInterval 1ms count=1\n    Distribute msg.Count\n        Sink","Distribute needs a whole number of copies, at least 2, written in the file")]
    [Arguments("Interval 1ms count=1\n    Distribute 1000000\n        Sink", "Distribute makes at most 256 copies of its branch, not 1,000,000.")]
    [Arguments("Interval 1ms count=1\n    Distribute 200\n        Distribute 200\n            Sink", "These copies would add 39,999 modules, and Distribute adds at most 2,048 to a pipeline, 199 of them already.")]
    [Arguments("Interval 1ms count=1\n    Distribute 2\n        Sink as Out\nTap Out\n    Sink", "Out is in a branch Distribute copies, so there's more than one of it")]
    [Arguments("Interval 1ms count=1\n    Batch\n        Sink", "Batch takes a size, as in Batch 100, a time, as in Batch within=1s, or the module to gather back by")]
    public async Task Combining_mistakes_say_what_they_are(string text, string expected)
    {
        var run = await TestRun.Start(text, run: false);

        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task A_module_knows_which_input_a_message_came_in_on()
    {
        var inputs = new ConcurrentQueue<(int Value, int Input)>();
        var builder = new PipelineBuilder("inputs");
        var first = builder.AddSource(() => new Numbers(1, 2));
        var second = builder.AddSource(() => new Numbers(10, 20));
        var both = builder.Add(() => new Map<Number>((n, context) => inputs.Enqueue((n.Value, context.Input))));
        builder.Connect(first, both).Connect(second, both);
        await using var pipeline = builder.Build();

        await Wait.For(pipeline.RunAsync());

        await Assert.That(inputs.OrderBy(i => i.Value).Select(i => i.Input)).IsEquivalentTo([1, 1, 2, 2]);
    }

    [Test]
    public async Task What_a_module_still_keeps_when_the_pipeline_halts_is_let_go()
    {
        var lease = new TestLease();
        var builder = new PipelineBuilder("hoarding");
        builder.Chain(builder.AddSource(() => new Leasing(lease, new Number(1))), builder.Add(() => new Hoard()));
        await using var pipeline = builder.Build();

        await Wait.For(pipeline.RunAsync());
        await Wait.For(lease.Closed);

        await Assert.That(lease.Closes).IsEqualTo(1);
    }

    [Test]
    public async Task A_flush_asked_for_while_a_message_is_handled_comes_before_the_next_message()
    {
        var events = new ConcurrentQueue<string>();
        var builder = new PipelineBuilder("flushing");
        builder.Chain(builder.AddSource(() => new Numbers(1, 2, 3)), builder.Add(() => new SlowFlusher(events)));
        await using var pipeline = builder.Build();

        await Wait.For(pipeline.RunAsync());

        // The flush timer fires 1 ms into the first message's 150 ms; the flush waits for the gap after it (P2).
        await Assert.That(string.Join(", ", events.Take(5))).IsEqualTo("start 1, end 1, flush, start 2, end 2");
    }

    // Asks to be flushed while it handles its first message, which takes a while.
    private sealed class SlowFlusher(ConcurrentQueue<string> events) : AInflection<Number>
    {
        protected override async ValueTask HandleAsync(Number message, ModuleContext context, CancellationToken cancellationToken)
        {
            events.Enqueue($"start {message.Value}");
            if (message.Value == 1)
            {
                context.FlushAfter(TimeSpan.FromMilliseconds(1));
                await Task.Delay(150, cancellationToken);
            }
            events.Enqueue($"end {message.Value}");
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            events.Enqueue("flush");
            return ValueTask.CompletedTask;
        }
    }

    // Keeps everything, and doesn't flush.
    private sealed class Hoard : AInflection<Number>
    {
        protected override ValueTask HandleAsync(Number message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestLease : Lease
    {
        private int _closes;

        public int Closes => Volatile.Read(ref _closes);

        protected override ValueTask OnClosedAsync()
        {
            Interlocked.Increment(ref _closes);
            return ValueTask.CompletedTask;
        }
    }

    // Emits each message with the lease, then one without, and runs until it's stopped.
    private sealed class LeasingThenWaiting(Lease lease, params Message[] messages) : ASource
    {
        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            using (lease.Hold())
            {
                foreach (var message in messages)
                    context.Emit(message, lease);
            }
            context.Emit(new Number(3));
            await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    // Emits each message with the same lease, holding it while it does.
    private sealed class Leasing(Lease lease, params Message[] messages) : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            using var hold = lease.Hold();
            foreach (var message in messages)
                context.Emit(message, lease);
            return Task.CompletedTask;
        }
    }
}

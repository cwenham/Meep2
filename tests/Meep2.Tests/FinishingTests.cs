using System.Collections.Concurrent;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;
using Numbers = Meep2.Tests.Support.Numbers;

namespace Meep2.Tests;

/// <summary>
/// What happens to messages modules keep as a pipeline finishes: what one module lets out in its last flush is flushed
/// from the modules below that keep it in turn, and finishing always ends.
/// </summary>
public class FinishingTests
{
    [Test]
    public async Task A_part_filled_batch_is_flushed_from_a_module_below_that_keeps_it()
    {
        var keeper = new Keeper();
        await RunAsync("batch", builder => builder.Chain(
            builder.AddSource(() => new Numbers(1, 2, 3)),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => keeper)));

        await Assert.That(keeper.LetOut.Cast<Batched>().Select(b => b.Count)).IsEquivalentTo([3]);
    }

    [Test]
    public async Task Part_filled_batches_one_under_another_all_go_out()
    {
        var keeper = new Keeper();
        await RunAsync("batches", builder => builder.Chain(
            builder.AddSource(() => new Numbers(1, 2, 3, 4, 5)),
            builder.Add(() => new Batch(new BatchParameters { Size = 2 })),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => keeper)));

        // One batch of one batch of three: a module below another isn't flushed until it has what that one lets out.
        var outer = keeper.LetOut.Cast<Batched>().ToList();
        await Assert.That(outer.Count).IsEqualTo(1);
        await Assert.That(outer[0].Count).IsEqualTo(1);
        await Assert.That(((Batched)outer[0].Items[0]).Items.Cast<Batched>().Select(b => b.Count)).IsEquivalentTo([2, 2, 1]);
    }

    [Test]
    public async Task Zip_pairs_what_a_batch_above_lets_out_last()
    {
        var run = await TestRun.Start("""
            + Interval 1ms count=2
                Batch 100
            + Interval 1ms count=1
            Zip
                Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").Select(m => m.GetType().Name)).IsEquivalentTo(["Zipped"]);
    }

    [Test]
    public async Task Finishing_ends_when_a_module_never_lets_go()
    {
        var hoard = new Hoard();
        await RunAsync("hoarding", builder => builder.Chain(
            builder.AddSource(() => new Numbers(1, 2, 3)),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => hoard)));

        // Flushed once: what it lets go of and keeps again in its own flush isn't anything new.
        await Assert.That(hoard.Flushes).IsEqualTo(1);
    }

    [Test]
    public async Task Finishing_ends_when_what_a_module_lets_out_comes_back_to_it()
    {
        var batches = new ConcurrentQueue<Batched>();
        await RunAsync("round", builder =>
        {
            var source = builder.AddSource(() => new Numbers(1, 2, 3));
            var batch = builder.Add(() => new Batch(new BatchParameters { Size = 100 }));
            var back = builder.Add(() => new Map<Batched>((b, context) =>
            {
                batches.Enqueue(b);
                context.Emit(b);
            }));
            builder.Chain(source, batch, back);
            builder.Connect(back, batch);
        });

        await Assert.That(batches.Select(b => b.Count)).IsEquivalentTo([3]);
    }

    [Test]
    public async Task A_module_in_a_loop_still_lets_out_what_comes_from_above_it()
    {
        var keeper = new Keeper();
        await RunAsync("retrying", builder =>
        {
            var source = builder.AddSource(() => new Numbers(1, 2, 3));
            var batch = builder.Add(() => new Batch(new BatchParameters { Size = 2 }));
            var kept = builder.Add(() => keeper);
            var back = builder.Add(() => new Map<Batched>((b, context) => context.Emit(b)));
            builder.Chain(source, batch, kept, back);
            builder.Connect(back, kept);
        });

        await Assert.That(keeper.LetOut.Cast<Batched>().Select(b => b.Count)).IsEquivalentTo([2, 1]);
    }

    [Test]
    public async Task A_meep_Send_says_a_part_filled_batch_wasnt_acknowledged()
    {
        var port = TestServer.FreePort();
        var runs = await Task.WhenAll(TestRun.Start($"""
            Numbers to=1 as Nums
                Batch 100
                    Send "meep://127.0.0.1:{port}/Nobody" drain=200ms
            """), TestRun.Start($"""
            Numbers to=1 as Nums
                Batch by fam.Nums
                    Send "meep://127.0.0.1:{port}/Nobody" drain=200ms
            """));

        foreach (var run in runs)
        {
            await Assert.That(run.Diagnostics).IsEqualTo("");
            await Assert.That(string.Join("\n", run.Notices)).Contains("stopped with 1 message not acknowledged after waiting 200ms");
        }
    }

    [Test]
    public async Task Batch_by_origin_gathers_what_a_batch_above_lets_out_last_and_isnt_lost_below()
    {
        var text = ProseSource.Hold("one\ntwo\nthree");
        var run = await TestRun.Start($"""
            Prose "{text}"
                Extract split=lines
                    Batch 2
                        Batch by fam.Prose
                            Batch 100
                                Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        var outer = run.At("Sink").Cast<Batched>().Single();
        var gathered = (Batched)outer.Items.Single();
        await Assert.That(gathered.Items.Cast<Batched>().Select(b => b.Count)).IsEquivalentTo([2, 1]);
    }

    private static async Task RunAsync(string name, Action<PipelineBuilder> build)
    {
        var builder = new PipelineBuilder(name);
        build(builder);
        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
    }

    // Keeps what it's given, and passes it on only when the pipeline is finishing.
    private sealed class Keeper : AInflection<Message>
    {
        private readonly List<Message> _kept = [];

        public ConcurrentQueue<Message> LetOut { get; } = new();

        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            _kept.Add(message);
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            if (!context.Finishing)
                return ValueTask.CompletedTask;
            foreach (var message in _kept)
            {
                LetOut.Enqueue(message);
                context.Emit(message);
            }
            _kept.Clear();
            return ValueTask.CompletedTask;
        }
    }

    // Lets go of what it keeps as it's flushed, and keeps it again.
    private sealed class Hoard : AInflection<Message>
    {
        private readonly List<Message> _kept = [];

        public int Flushes { get; private set; }

        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            _kept.Add(message);
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Flushes++;
            foreach (var message in _kept)
            {
                context.LetGo(message);
                context.Keep(message);
            }
            return ValueTask.CompletedTask;
        }
    }
}

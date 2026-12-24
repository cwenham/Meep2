using System.Collections.Concurrent;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Ack and Confirm: consumer acknowledgements and publisher confirms (acknowledgements.md, Q684–Q690).</summary>
public class AcknowledgementTests
{
    /// <summary>What a queue was told and what a broker confirmed, in the order it happened, as "ack a", "reject b requeue", "confirm a".</summary>
    private sealed class Log
    {
        private readonly ConcurrentQueue<string> _entries = new();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly ConcurrentDictionary<string, TimeSpan> _when = new();

        public void Add(string entry)
        {
            _when.TryAdd(entry, _clock.Elapsed);
            _entries.Enqueue(entry);
        }

        /// <summary>How long after the run started an entry was added.</summary>
        public TimeSpan When(string entry) => _when[entry];

        /// <summary>The reason each rejected delivery was given, by its name.</summary>
        public ConcurrentDictionary<string, string?> Reasons { get; } = new();

        public IReadOnlyList<string> Entries => [.. _entries];

        public string Text => string.Join(", ", _entries);
    }

    /// <summary>A message taken from a queue.</summary>
    public sealed record Delivered(string Text) : Message, IHasText;

    /// <summary>A delivery's lease, which records how it was settled, as a queue's would.</summary>
    private sealed class FakeDelivery(string name, Log log) : Lease, IAckLease
    {
        private int _settled;

        public bool IsSettled => Volatile.Read(ref _settled) != 0;

        public ValueTask<bool> AckAsync(Message message, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
                return ValueTask.FromResult(false);
            log.Add($"ack {name}");
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> RejectAsync(Message message, bool requeue, string? reason, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
                return ValueTask.FromResult(false);
            log.Reasons[name] = reason;
            log.Add($"reject {name}{(requeue ? " requeue" : "")}");
            return ValueTask.FromResult(true);
        }

        protected override ValueTask OnClosedAsync()
        {
            if (!IsSettled)
                log.Add($"unsettled {name}");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Delivers each word as a message from a queue, with a lease of its own; with <c>open=true</c>, then stays open
    /// until the pipeline stops, as a queue's consumer does.
    /// </summary>
    [Emits(typeof(Delivered))]
    private sealed class Queue(QueueParameters parameters, Log log) : ASource
    {
        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            foreach (var text in parameters.Texts.Split(','))
                context.Emit(new Delivered(text), new FakeDelivery(text, log));
            if (parameters.Open)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    public sealed record QueueParameters
    {
        [Positional]
        public required string Texts { get; init; }

        public bool Open { get; init; }
    }

    /// <summary>
    /// A Send that learns later whether a message was sent, as a publisher learns from a broker's confirms: it fails one
    /// message, never confirms another, and confirms the rest after a while.
    /// </summary>
    private sealed class Publish(PublishParameters parameters, Log log) : APassthrough<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            var text = message is IHasText has ? has.Text : message.ToString();
            if (text == parameters.Fail)
            {
                context.EmitError($"the broker refused {text}");
                return ValueTask.CompletedTask;
            }
            if (context.DeferReceipt() is not { } receipt || text == parameters.Never)
                return ValueTask.CompletedTask;
            _ = Task.Run(async () =>
            {
                await Task.Delay(parameters.Delay);
                log.Add($"confirm {text}");
                receipt.Confirm();
            });
            return ValueTask.CompletedTask;
        }
    }

    public sealed record PublishParameters
    {
        public string? Fail { get; init; }

        public string? Never { get; init; }

        public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(50);
    }

    private sealed record Run(LoadResult Result, ConcurrentQueue<(string Module, Message Message)> Received, ConcurrentQueue<ErrorMessage> Unhandled, Log Log)
    {
        public string Diagnostics => string.Join("\n", Result.Diagnostics);

        public IReadOnlyList<Message> At(string module) => [.. Received.Where(r => r.Module == module).Select(r => r.Message)];

        public string Errors => string.Join("\n", Received.Select(r => r.Message).OfType<ErrorMessage>().Concat(Unhandled).Select(e => e.Error));
    }

    private static Task<Run> Start(string text, TimeSpan? stopAfter = null) =>
        Start(text, stopAfter is { } wait ? _ => Task.Delay(wait) : null, TimeProvider.System);

    // Runs a pipeline until it finishes, or until <paramref name="meanwhile"/> has, when it's stopped.
    private static async Task<Run> Start(string text, Func<Log, Task>? meanwhile, TimeProvider time)
    {
        var log = new Log();
        var received = new ConcurrentQueue<(string, Message)>();
        var unhandled = new ConcurrentQueue<ErrorMessage>();
        var registry = new ModuleRegistry()
            .AddAssembly(CoreModules.Assembly)
            .Add("Sink", () => new TestSink(received))
            .Add("Boom", () => new Boom())
            .Add<Queue, QueueParameters>("Queue", p => new Queue(p, log))
            .Add<Publish, PublishParameters>("Publish", p => new Publish(p, log))
            .AddMessageType(typeof(Delivered));
        var options = new PipelineOptions
        {
            UnhandledError = unhandled.Enqueue,
            Credential = Meep2.SDK.Security.PipelineCredential.Owner("a test built it"),
            Time = time,
        };
        var result = new PipelineLoader(registry).Load(Script.Parse(text), options);
        if (result.Pipeline is { } pipeline)
        {
            await using (pipeline)
            {
                var running = pipeline.RunAsync();
                if (meanwhile is not null)
                {
                    await meanwhile(log);
                    await Stopping.StopAsync(pipeline, running, unhandled);
                }
                else
                {
                    await Wait.For(running);
                }
            }
        }
        return new Run(result, received, unhandled, log);
    }

    [Test]
    public async Task Ack_acknowledges_each_message_from_a_queue()
    {
        var run = await Start("""
            Queue "a,b,c"
                Ack
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.Log.Entries.Order()).IsEquivalentTo(["ack a", "ack b", "ack c"]);
        await Assert.That(run.At("Sink").Count).IsEqualTo(3);
    }

    [Test]
    public async Task Ack_finds_the_lease_on_what_was_made_from_the_message()
    {
        var run = await Start("""
            Queue "a"
                Extract split=lines
                    Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("ack a");
    }

    [Test]
    public async Task Ack_rejects_an_error_without_requeueing_it_and_the_error_doesnt_stop_the_pipeline()
    {
        var run = await Start("""
            Queue "a,b"
                Boom
                    Ack
            """);

        // Rejected errors are still logged, as Send's answered ones are, but the pipeline carries on (Q100).
        await Assert.That(run.Log.Entries.Order()).IsEquivalentTo(["reject a", "reject b"]);
        await Assert.That(run.Unhandled.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Without_Confirm_Ack_acknowledges_a_message_before_its_Send_has_failed()
    {
        // Send is a passthrough: the message reaches Ack before it's sent, and the Send's error comes too late (Q157).
        var run = await Start("""
            Queue "a,b"
                Publish fail="b"
                    Ack
            """);

        await Assert.That(run.Log.Entries.Order()).IsEquivalentTo(["ack a", "ack b"]);
    }

    [Test]
    public async Task Ack_requeues_when_asked()
    {
        var run = await Start("""
            Queue "a"
                Publish fail="a"
                    Confirm
                        Ack requeue=true
            """);

        await Assert.That(run.Log.Text).IsEqualTo("reject a requeue");
    }

    [Test]
    public async Task Ack_rejects_for_each_message_reject_says_to()
    {
        var run = await Start("""
            Queue "keep,drop"
                Ack reject=msg.Text == "drop"
            """);

        await Assert.That(run.Diagnostics + run.Errors).IsEqualTo("");
        await Assert.That(string.Join(", ", run.Log.Entries.Order())).IsEqualTo("ack keep, reject drop");
    }

    [Test]
    public async Task Ack_says_when_theres_nothing_to_acknowledge()
    {
        var run = await Start("""
            Interval 1ms count=1
                Ack
                    Sink
            """);

        await Assert.That(run.Errors).Contains("didn't come from anything that wants acknowledging");
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task A_message_split_into_pieces_is_acknowledged_once_its_batch_is_gathered()
    {
        var run = await Start("""
            Queue "a"
                Extract split=lines
                    Batch by fam.Queue
                        Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("ack a");
    }

    [Test]
    public async Task Confirm_holds_each_message_until_the_send_above_it_is_confirmed()
    {
        var run = await Start("""
            Queue "a,b"
                Publish
                    Confirm
                        Ack
                            Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.Errors).IsEqualTo("");
        var entries = run.Log.Entries.ToList();
        foreach (var name in new[] { "a", "b" })
            await Assert.That(entries.IndexOf($"confirm {name}")).IsLessThan(entries.IndexOf($"ack {name}"));
        await Assert.That(run.At("Sink").Count).IsEqualTo(2);
    }

    [Test]
    public async Task Confirm_turns_a_failed_send_into_an_error_that_Ack_rejects()
    {
        var run = await Start("""
            Queue "a,b"
                Publish fail="b"
                    Confirm
                        Ack
                            Sink
            """);

        await Assert.That(run.Log.Entries.Order()).IsEquivalentTo(["ack a", "confirm a", "reject b"]);
        var error = run.At("Sink").OfType<ErrorMessage>().Single();
        await Assert.That(error.Error).Contains("couldn't send it: the broker refused b");
        await Assert.That(error.Parent).IsTypeOf<Delivered>();
    }

    [Test]
    public async Task Confirm_gives_up_on_a_send_that_isnt_confirmed_in_time()
    {
        var run = await Start("""
            Queue "a,b"
                Publish never="b"
                    Confirm within=200ms
                        Ack
                            Sink
            """);

        await Assert.That(run.Log.Entries.Order()).IsEquivalentTo(["ack a", "confirm a", "reject b"]);
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error).Contains("didn't confirm it was sent within 200ms");
    }

    [Test]
    public async Task Confirm_waits_through_the_modules_between_it_and_the_send()
    {
        var run = await Start("""
            Queue "a"
                Publish delay=200ms
                    Extract split=lines
                        Confirm
                            Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("confirm a, ack a");
    }

    [Test]
    public async Task Confirm_doesnt_wait_for_a_send_in_another_branch()
    {
        var run = await Start("""
            Queue "a"
                Publish never="a"
                    Confirm within=300ms
                        Sink as Late
                Confirm within=10s
                    Ack
                        Sink
            """);

        // The second Confirm has no Send above it, so it says so, and passes the message on at once.
        await Assert.That(run.Diagnostics).Contains("there's none above it");
        await Assert.That(run.Log.Text).IsEqualTo("ack a");
        await Assert.That(run.At("Sink").Single()).IsTypeOf<Delivered>();
        await Assert.That(run.At("Late").OfType<ErrorMessage>().Single().Error).Contains("didn't confirm it");
    }

    [Test]
    public async Task Confirm_confirms_an_ordinary_passthrough_once_its_handled()
    {
        var run = await Start("""
            Queue "a"
                WriteLine "{msg.Text}"
                    Confirm
                        Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("ack a");
    }

    [Test]
    public async Task Confirm_waits_for_confirms_when_the_pipeline_finishes()
    {
        var run = await Start("""
            Queue "a"
                Publish delay=300ms
                    Confirm
                        Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("confirm a, ack a");
    }

    [Test]
    public async Task Confirm_can_be_told_to_wait_longer_than_a_timer_can()
    {
        var run = await Start("""
            Queue "a"
                Publish delay=300ms
                    Confirm within=60d
                        Ack
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("confirm a, ack a");
    }

    [Test]
    public async Task Confirm_waits_for_the_sending_of_a_batch_let_out_as_the_pipeline_finishes()
    {
        var run = await Start("""
            Queue "a"
                Batch 100
                    Publish delay=100ms
                        Confirm
                            Ack
                                Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Entries[^1]).IsEqualTo("ack a");
        await Assert.That(run.At("Sink").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Confirm_tells_the_pipeline_stopped_before_a_send_was_confirmed()
    {
        var run = await Start("""
            Queue "a"
                Publish never="a"
                    Confirm within=1h
                        Sink
            """, stopAfter: TimeSpan.FromMilliseconds(300));

        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error).Contains("The pipeline stopped before");
        await Assert.That(run.Log.Text).IsEqualTo("unsettled a");
    }

    [Test]
    public async Task Reject_gives_up_a_message_the_pipeline_decides_against_without_requeueing_it()
    {
        var run = await Start("""
            Queue "keep,drop"
                Where msg.Text == "drop"
                    Reject reason="not wanted"
                        Sink
                Where msg.Text != "drop"
                    Ack
            """);

        await Assert.That(run.Diagnostics + run.Errors).IsEqualTo("");
        await Assert.That(string.Join(", ", run.Log.Entries.Order())).IsEqualTo("ack keep, reject drop");
        await Assert.That(run.Log.Reasons["drop"]).IsEqualTo("not wanted");
        await Assert.That(run.At("Sink").Single()).IsTypeOf<Delivered>();
        await Assert.That(run.Unhandled.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Reject_requeues_when_asked()
    {
        var run = await Start("""
            Queue "a"
                Reject requeue=true
            """);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("reject a requeue");
    }

    [Test]
    public async Task Reject_holds_a_message_for_its_delay_before_rejecting_it()
    {
        // On a clock the test moves, so a busy computer can't make it late.
        var time = new FakeTime();
        var run = await Start("""
            Queue "a" open=true
                Reject requeue=true delay=300ms
                    Sink
            """, async log =>
        {
            await Wait.Until(() => time.TimerCount == 1); // it holds the message
            time.Advance(TimeSpan.FromMilliseconds(299));
            await Task.Delay(50);
            await Assert.That(log.Text).IsEqualTo("").Because("it's held for 300 ms");
            time.Advance(TimeSpan.FromMilliseconds(1));
            await Wait.Until(() => log.Text != "");
        }, time);

        await Assert.That(run.Errors).IsEqualTo("");
        await Assert.That(run.Log.Text).IsEqualTo("reject a requeue");
        await Assert.That(run.At("Sink").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Reject_rejects_what_its_holding_at_once_when_the_pipeline_stops()
    {
        var run = await Start("""
            Queue "a" open=true
                Reject requeue=true delay=1m
            """, stopAfter: TimeSpan.FromMilliseconds(300));

        await Assert.That(run.Log.Text).IsEqualTo("reject a requeue");
        await Assert.That(run.Log.When("reject a requeue")).IsLessThan(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Reject_gives_an_errors_own_text_as_the_reason()
    {
        var run = await Start("""
            Queue "a"
                Boom
                    Reject
            """);

        await Assert.That(run.Log.Text).IsEqualTo("reject a");
        await Assert.That(run.Log.Reasons["a"]).IsNotNull();
    }

    [Test]
    public async Task Reject_says_when_theres_nothing_to_reject()
    {
        var run = await Start("""
            Interval 1ms count=1
                Reject
            """);

        await Assert.That(run.Errors).Contains("Reject settles messages taken from a queue");
    }
}

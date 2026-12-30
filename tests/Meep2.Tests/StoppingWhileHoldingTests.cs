using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Stopping a pipeline while a module holds messages whose leases their source waits for, as a Batch holds a request to a
/// Listen: it stops at once rather than after <see cref="PipelineOptions.DrainTimeout"/>, and whoever waits is answered.
/// <see cref="Wait.Limit"/> is shorter than that timeout, so a pipeline that waits for it fails these.
/// </summary>
public class StoppingWhileHoldingTests
{
    [Test]
    [Arguments("Batch 2\n        Send text=\"hi\"", HttpStatusCode.OK, "hi")]
    [Arguments("Batch 2", HttpStatusCode.InternalServerError, "No module answered this request.")]
    [Arguments("Batch within=1h\n        Send text=\"hi\"", HttpStatusCode.OK, "hi")]
    [Arguments("Batch 2\n        Batch by fam.Asked\n            Send text=\"hi\"", HttpStatusCode.OK, "hi")]
    [Arguments("Batch 2\n        Batch 2\n            Send text=\"hi\"", HttpStatusCode.OK, "hi")]
    public async Task A_client_whose_request_is_held_is_answered_as_the_pipeline_stops(string below, HttpStatusCode status, string text)
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($"Listen \"http://127.0.0.1:{port}/\" as Asked\n    {below}\n");
        await Listening(running);
        using var http = new HttpClient();
        var asking = http.PostAsync(new Uri($"http://127.0.0.1:{port}/"), new StringContent("x"));
        await Handled(running, "Batch");
        await Assert.That(asking.IsCompleted).IsFalse();

        await StopAsync(running);

        using var answer = await Wait.For(asking);
        await Assert.That(answer.StatusCode).IsEqualTo(status);
        await Assert.That(await answer.Content.ReadAsStringAsync()).IsEqualTo(text);
    }

    [Test]
    public async Task A_pipeline_stops_when_the_client_whose_request_is_held_has_gone()
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($"""
            Listen "http://127.0.0.1:{port}/"
                Batch 2
            """);
        await Listening(running);
        using (var http = new HttpClient())
        using (var gone = new CancellationTokenSource())
        {
            var asking = http.PostAsync(new Uri($"http://127.0.0.1:{port}/"), new StringContent("x"), gone.Token);
            await Handled(running, "Batch");
            await gone.CancelAsync();
            await Assert.That(async () => await asking).Throws<OperationCanceledException>();
        }

        await StopAsync(running);
    }

    [Test]
    public async Task A_request_Zip_holds_is_answered_as_the_pipeline_stops()
    {
        var (left, right) = (TestServer.FreePort(), TestServer.FreePort());
        await using var running = TestRun.Begin($"""
            + Listen "http://127.0.0.1:{left}/"
            + Listen "http://127.0.0.1:{right}/"
            Zip
                Sink
            """);
        await Listening(running, 2);
        using var http = new HttpClient();
        var asking = http.PostAsync(new Uri($"http://127.0.0.1:{left}/"), new StringContent("x"));
        await Handled(running, "Zip");

        await StopAsync(running);

        using var answer = await Wait.For(asking);
        await Assert.That(answer.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(running.Run.At("Sink").OfType<ErrorMessage>().Single().Error).IsEqualTo("Nothing came on Zip's input 2 to pair with this message.");
    }

    [Test]
    public async Task Expect_doesnt_hold_a_request_so_it_is_answered_at_once()
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($"""
            Listen "http://127.0.0.1:{port}/"
                Expect every=1h
            """);
        await Listening(running);
        using var http = new HttpClient();
        using var answer = await Wait.For(http.PostAsync(new Uri($"http://127.0.0.1:{port}/"), new StringContent("x")));
        await Assert.That(answer.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);

        await StopAsync(running);
    }

    [Test]
    [Arguments("Batch 3")]
    [Arguments("Zip")]
    public async Task With_saved_state_a_held_request_is_let_go_and_only_the_rest_is_kept_for_the_restart(string holder)
    {
        using var temp = new TemporaryFolder();
        var state = new StateSettings { Folder = Path.Combine(temp.Path, "p"), Sync = false, Flush = TimeSpan.FromDays(1), ClockSynchronised = () => true };
        var port = TestServer.FreePort();
        var verb = holder.Split(' ')[0];
        var text = $"""
            + Listen "http://127.0.0.1:{port}/"
            + Interval 1d
                Where false
            {holder}
                Sink
            """;
        await using (var first = TestRun.Begin(text, state: state))
        {
            await Listening(first);
            using var http = new HttpClient();
            var asking = http.PostAsync(new Uri($"http://127.0.0.1:{port}/"), new StringContent("x"));
            await Handled(first, verb);
            if (verb == "Batch")
            {
                first.Pipeline.Inject(first.Pipeline.Modules.Single(m => m.Verb == verb), new Tick(1));
                await Handled(first, verb, 2);
            }

            await StopAsync(first);

            using var answer = await Wait.For(asking);
            await Assert.That(answer.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
            await Assert.That(first.Run.At("Sink")).IsEmpty();
        }

        await using var second = TestRun.Begin(text, state: state);
        await second.Quiet();
        var module = second.Pipeline.Modules.Single(m => m.Verb == verb);
        if (verb == "Batch")
        {
            second.Pipeline.Inject(module, new Tick(2));
            second.Pipeline.Inject(module, new Tick(3));
            await Wait.Until(() => second.Run.At("Sink").Any());
            await Assert.That(second.Run.At("Sink").Cast<Batched>().Single().Items.Cast<Tick>().Select(t => t.Count)).IsEquivalentTo([1L, 2L, 3L]);
        }
        else
        {
            await Assert.That(second.Run.At("Sink")).IsEmpty();
        }
    }

    [Test]
    public async Task A_pipeline_stops_while_a_live_change_waits_for_a_Listen_it_removes()
    {
        var port = TestServer.FreePort();
        await using var live = TestRun.BeginLive($"""
            + Listen "http://127.0.0.1:{port}/"
            + Interval 1d
                Where false
            Batch 2
                Sink
            """);
        var pipeline = live.Pipeline.Pipeline;
        await Wait.Until(() => pipeline.GetListening().Count == 1);
        using var http = new HttpClient();
        var asking = http.PostAsync(new Uri($"http://127.0.0.1:{port}/"), new StringContent("x"));
        await Wait.Until(() => pipeline.GetStats(pipeline.Modules.Single(m => m.Verb == "Batch")).Handled >= 1);
        var changing = live.Pipeline.ChangeAsync("""
            Interval 1d
                Where false
                    Batch 2
                        Sink
            """);
        await Wait.Until(() => pipeline.GetListening().Count == 0 || pipeline.Modules.All(m => m.Verb != "Listen"));

        pipeline.Stop();

        await Wait.For(pipeline.Completion);
        await Wait.For(changing);
        using var answer = await Wait.For(asking);
        await Assert.That(answer.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
    }

    [Test]
    public async Task A_tcp_connection_whose_message_is_held_is_closed_as_the_pipeline_stops()
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($"""
            Listen "tcp://127.0.0.1:{port}"
                Batch 2
                    Send text="hi"
            """);
        await Listening(running);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync("x\n"u8.ToArray());
        await Handled(running, "Batch");

        await StopAsync(running);

        using var reader = new StreamReader(client.GetStream());
        await Assert.That(await Wait.For(reader.ReadToEndAsync())).IsEqualTo("hi\n");
    }

    [Test]
    public async Task A_websocket_whose_message_is_held_is_closed_as_the_pipeline_stops()
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($"""
            Listen "ws://127.0.0.1:{port}/"
                Batch 2
                    Send text="hi"
            """);
        await Listening(running);
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
        await client.SendAsync("x"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        await Handled(running, "Batch");

        running.Pipeline.Stop();

        var buffer = new byte[1024];
        var answer = await Wait.For(client.ReceiveAsync(buffer, CancellationToken.None));
        await Assert.That(Encoding.UTF8.GetString(buffer, 0, answer.Count)).IsEqualTo("hi");
        await Wait.For(client.ReceiveAsync(buffer, CancellationToken.None));
        await Assert.That(client.CloseStatus).IsEqualTo(WebSocketCloseStatus.EndpointUnavailable);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await Wait.For(running.Pipeline.Completion);
    }

    [Test]
    public async Task What_a_module_never_lets_go_of_doesnt_hold_up_the_source_that_leased_it()
    {
        var source = new Lessor();
        var hoarder = new Hoarder();
        await StopWhileHeldAsync(source, () => hoarder.Kept >= 1, builder => builder.Chain(builder.AddSource(() => source), builder.Add(() => hoarder)));

        await Assert.That(hoarder.LastFlushes).IsGreaterThanOrEqualTo(1); // it had its chance first
        await Assert.That(source.Leases.All(lease => lease.IsClosed)).IsTrue();
    }

    [Test]
    public async Task What_comes_back_round_a_loop_doesnt_hold_up_the_source_that_leased_it()
    {
        var source = new Lessor();
        await StopWhileHeldAsync(source, () => source.Leases.Count >= 1, builder =>
        {
            var leased = builder.AddSource(() => source);
            var batch = builder.Add(() => new Batch(new BatchParameters { Size = 100 }));
            var back = builder.Add(() => new Map<Batched>((b, context) => context.Emit(b)));
            builder.Chain(leased, batch, back);
            builder.Connect(back, batch);
        });

        await Assert.That(source.Leases.All(lease => lease.IsClosed)).IsTrue();
    }

    [Test]
    public async Task A_leased_message_a_source_emits_once_its_first_is_let_go_is_let_go_too()
    {
        var source = new Lessor { Afterwards = 2 };
        var batches = new Collect<Batched>();
        await StopWhileHeldAsync(source, () => source.Leases.Count >= 1, builder => builder.Chain(
            builder.AddSource(() => source),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => batches)));

        await Assert.That(batches.Received.Select(b => b.Count)).IsEquivalentTo([1, 1, 1]);
        await Assert.That(source.Leases.Count).IsEqualTo(3);
        await Assert.That(source.Leases.All(lease => lease.IsClosed)).IsTrue();
    }

    [Test]
    public async Task Messages_without_leases_still_wait_for_their_source_to_finish()
    {
        var release = new TaskCompletionSource();
        var emitted = new TaskCompletionSource();
        var batches = new Collect<Batched>();
        var builder = new PipelineBuilder();
        builder.Chain(
            builder.AddSource(() => new SlowToStop(emitted, release.Task)),
            builder.Add(() => new Batch(new BatchParameters { Size = 100 })),
            builder.Add(() => batches));
        await using var pipeline = builder.Build();
        var run = pipeline.RunAsync();
        await Wait.For(emitted.Task);
        await Wait.For(pipeline.WhenQuietAsync());

        pipeline.Stop();
        await Task.Delay(100);
        await Assert.That(batches.Received).IsEmpty();
        release.SetResult();
        await Wait.For(run);

        // One batch of both: it wasn't sent early, as no lease was waited for.
        await Assert.That(batches.Received.Select(b => b.Count)).IsEquivalentTo([2]);
    }

    // Quiet() says only that a Listen has started, which may be before its port is open.
    private static Task Listening(TestRun.Running running, int listens = 1) => Wait.Until(() => running.Pipeline.GetListening().Count == listens);

    private static Task Handled(TestRun.Running running, string verb, int count = 1)
    {
        var module = running.Pipeline.Modules.First(m => m.Verb == verb);
        return Wait.Until(() => running.Pipeline.GetStats(module).Handled >= count);
    }

    private static async Task StopAsync(TestRun.Running running)
    {
        running.Pipeline.Stop();
        await Wait.For(running.Pipeline.Completion);
    }

    private static async Task StopWhileHeldAsync(Lessor source, Func<bool> held, Action<PipelineBuilder> build)
    {
        var builder = new PipelineBuilder();
        build(builder);
        await using var pipeline = builder.Build();
        var run = pipeline.RunAsync();
        await Wait.Until(held);
        await Wait.For(pipeline.WhenQuietAsync());
        await Assert.That(source.Leases.First().IsClosed).IsFalse();

        pipeline.Stop();
        await Wait.For(run);
    }

    private sealed class PlainLease : Lease
    {
        protected override ValueTask OnClosedAsync() => ValueTask.CompletedTask;
    }

    // Emits a message with a lease and, once stopped, waits for the lease to close before it finishes, as a Listen does;
    // then does it again as many times as it's told to.
    private sealed class Lessor : ASource
    {
        public ConcurrentQueue<Lease> Leases { get; } = new();

        public int Afterwards { get; init; }

        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            var lease = Emit(context);
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await lease.Closed;
            for (var i = 0; i < Afterwards; i++)
                await Emit(context).Closed;
        }

        private PlainLease Emit(ModuleContext context)
        {
            var lease = new PlainLease();
            Leases.Enqueue(lease);
            context.Emit(new Number(Leases.Count), lease);
            return lease;
        }
    }

    // Emits one message, and another once it's been stopped and then released.
    private sealed class SlowToStop(TaskCompletionSource emitted, Task release) : ASource
    {
        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            context.Emit(new Number(1));
            emitted.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await release;
            context.Emit(new Number(2));
        }
    }

    // Keeps what it's given and never lets go.
    private sealed class Hoarder : AInflection<Message>
    {
        private int _kept;
        private int _lastFlushes;

        public int Kept => Volatile.Read(ref _kept);

        public int LastFlushes => Volatile.Read(ref _lastFlushes);

        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            Interlocked.Increment(ref _kept);
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            if (context.Finishing)
                Interlocked.Increment(ref _lastFlushes);
            return ValueTask.CompletedTask;
        }
    }
}

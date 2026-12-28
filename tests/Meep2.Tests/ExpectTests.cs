using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Expect: noticing what didn't happen (expect.md, Q375–Q390), under a fake clock.</summary>
public class ExpectTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // Heartbeats are ticks sent in by hand: msg.Payload is the device, and msg.Count 0 says goodbye. The Interval
    // keeps the pipeline running; Where false keeps its tick away from Expect.
    private const string Heartbeats = """
        Interval 1d
            Where false
                Expect by msg.Payload every=15m{0}
                    Sink
        """;

    private static Tick Beat(string device, long count = 1) => new(count) { Payload = device };

    [Test]
    public async Task A_key_that_goes_quiet_is_missing_once()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, ""), timers: 1);
        await run.Send("Expect", Beat("bed-1"));

        await run.Advance(14 * Minute);
        await Assert.That(run.Missing).IsEmpty();

        await run.Advance(2 * Minute);
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing[0].Key).IsEqualTo("bed-1");
        await Assert.That(missing[0].Times).IsEqualTo(1);
        await Assert.That(missing[0].LastSeen).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Assert.That(missing[0].Due).IsEqualTo(FakeTime.Start.UtcDateTime + 15 * Minute);
        await Assert.That(((Tick)missing[0].Parent!).Payload).IsEqualTo("bed-1"); // made from the last heartbeat (Q379)

        await run.Advance(2 * TimeSpan.FromHours(1));
        await run.Settle();
        await Assert.That(run.Missing.Count).IsEqualTo(1); // once per silence (Q381)
    }

    [Test]
    public async Task A_key_that_comes_back_is_late_and_expected_again()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, ""), timers: 1);
        await run.Send("Expect", Beat("bed-1"));
        await run.Advance(20 * Minute);
        await run.WaitForMissing(1);

        await run.Send("Expect", Beat("bed-1"));
        var late = run.At<Late>().Single();
        await Assert.That(late.Key).IsEqualTo("bed-1");
        await Assert.That(late.Times).IsEqualTo(1);
        await Assert.That(late.LastSeen).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Assert.That(late.MissingSince).IsEqualTo(FakeTime.Start.UtcDateTime + 15 * Minute); // when it was due
        await Assert.That(late.Parent).IsTypeOf<Tick>();

        await run.Advance(16 * Minute);
        var missing = await run.WaitForMissing(2);
        await Assert.That(missing[1].Times).IsEqualTo(1);
        await Assert.That(missing[1].LastSeen).IsEqualTo(FakeTime.Start.UtcDateTime + 20 * Minute);
    }

    [Test]
    public async Task Again_repeats_while_a_key_stays_quiet()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, " again=1h"), timers: 1);
        await run.Send("Expect", Beat("bed-1"));

        await run.Advance(15 * Minute);
        await run.WaitForMissing(1);
        await run.WaitForTimers(2); // the next reminder's
        await run.Advance(TimeSpan.FromHours(1));
        await run.WaitForMissing(2);
        await run.WaitForTimers(2);
        await run.Advance(TimeSpan.FromHours(1));
        var missing = await run.WaitForMissing(3);

        await Assert.That(missing.Select(m => m.Times)).IsEquivalentTo([1, 2, 3]);
        await run.Send("Expect", Beat("bed-1"));
        await Assert.That(run.At<Late>().Single().Times).IsEqualTo(3);
    }

    [Test]
    public async Task Without_by_anything_at_all_is_expected_from_the_start()
    {
        await using var run = await Watching.Begin("""
            Interval 1d
                Where false
                    Expect every=1h
                        Sink
            """, timers: 2);

        await run.Advance(TimeSpan.FromMinutes(61));
        var missing = await run.WaitForMissing(1);

        await Assert.That(missing[0].Key).IsEqualTo("");
        await Assert.That(missing[0].LastSeen).IsNull();
        await Assert.That(missing[0].Parent).IsTypeOf<VerifiedMessage>(); // the pipeline's own credential
    }

    [Test]
    public async Task Keys_are_expected_from_the_start()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, " keys=\"bed-1, bed-2\""), timers: 2);
        await run.Advance(10 * Minute);
        await run.Send("Expect", Beat("bed-1"));

        await run.Advance(6 * Minute);
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing[0].Key).IsEqualTo("bed-2");
        await Assert.That(missing[0].LastSeen).IsNull();

        await run.WaitForTimers(2); // bed-1's
        await run.Advance(10 * Minute);
        missing = await run.WaitForMissing(2);
        await Assert.That(missing[1].Key).IsEqualTo("bed-1");
    }

    [Test]
    public async Task Until_stops_a_key_and_forget_drops_one_gone_quiet()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, " until=msg.Count == 0 forget=1h"), timers: 1);
        await run.Send("Expect", Beat("bed-1"));
        await run.Send("Expect", Beat("bed-2"));
        await run.Send("Expect", Beat("bed-1", count: 0)); // goodbye

        await run.Advance(16 * Minute);
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing[0].Key).IsEqualTo("bed-2");

        await run.WaitForTimers(2); // when bed-2 is forgotten
        await run.Advance(TimeSpan.FromHours(1));
        await run.Settle();
        await run.Send("Expect", Beat("bed-2"));
        await Assert.That(run.At<Late>()).IsEmpty(); // forgotten, so it's new, not late
        await Assert.That(run.At<Message>().Count).IsEqualTo(1); // the goodbye emitted nothing either
    }

    [Test]
    public async Task A_follow_up_in_time_is_quiet_and_one_that_never_comes_is_missing()
    {
        await using var run = await Watching.Begin("""
            Interval 1d
                Where false
                    Derive as Orders
                        Expect by msg.Text after=Orders within=48h
                            Sink
                            WriteLine "Order {msg.Key} from {fam.Orders.Text} hasn't shipped" @no-errors
            """, timers: 1);
        await run.Send("Orders", new TextMessage("o-1"), reachingExpect: 1);
        await run.Send("Orders", new TextMessage("o-2"), reachingExpect: 1);
        await run.Advance(TimeSpan.FromHours(24));
        await run.Send("Expect", new TextMessage("o-1")); // shipped
        await run.Send("Orders", new TextMessage("o-2"), reachingExpect: 1); // sent again: the clock keeps running (Q378)
        await run.Send("Expect", new TextMessage("o-9")); // a shipment for an order Expect never saw

        await run.Advance(TimeSpan.FromHours(25));
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing.Single().Key).IsEqualTo("o-2");
        await Assert.That(missing[0].Parent!.EmittedBy!.Name).IsEqualTo("Orders");
        await Assert.That(missing[0].LastSeen).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Wait.Until(() => run.Output.Contains("Order o-2 from o-2 hasn't shipped"));

        await run.Send("Expect", new TextMessage("o-2")); // shipped late
        await Assert.That(run.At<Late>().Single().Key).IsEqualTo("o-2");
        await run.Send("Expect", new TextMessage("o-2"));
        await Assert.That(run.At<Late>().Count).IsEqualTo(1); // forgotten once it came
    }

    [Test]
    public async Task After_can_be_a_condition()
    {
        await using var run = await Watching.Begin("""
            Interval 1d
                Where false
                    Expect by msg.Payload after=msg.Count == 1 within=1h
                        Sink
            """, timers: 1);
        await run.Send("Expect", Beat("o-1", count: 1));
        await run.Send("Expect", Beat("o-2", count: 1));
        await run.Send("Expect", Beat("o-1", count: 2));

        await run.Advance(TimeSpan.FromMinutes(61));
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing.Single().Key).IsEqualTo("o-2");
    }

    [Test]
    public async Task Past_its_limit_a_new_key_is_an_error()
    {
        await using var run = await Watching.Begin("""
            defaults
                key-limit = 2
            Interval 1d
                Where false
                    Expect by msg.Payload every=15m
                        Sink
            """, timers: 1);
        await run.Send("Expect", Beat("a"));
        await run.Send("Expect", Beat("b"));
        await run.Send("Expect", Beat("c"));
        await run.Send("Expect", Beat("a")); // a key it watches still counts

        var error = run.At<ErrorMessage>().Single();
        await Assert.That(error.Error).IsEqualTo("Expect is already watching 2 keys, its limit, so it isn't watching c.");
        await run.Advance(16 * Minute);
        var missing = await run.WaitForMissing(2);
        await Assert.That(missing.Select(m => m.Key).Order()).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task A_message_with_no_key_is_ignored_and_errors_pass_through()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, ""), timers: 1);
        await run.Send("Expect", new Tick(1)); // no payload, so no key (Q390)
        await run.Send("Expect", new ErrorMessage { Error = "from upstream" }, reachingExpect: 0); // by= doesn't fit it, so it goes past

        await run.Advance(TimeSpan.FromHours(1));
        await run.Settle();
        await Assert.That(run.Missing).IsEmpty();
        await Assert.That(run.At<ErrorMessage>().Single().Error).IsEqualTo("from upstream");
    }

    [Test]
    public async Task Missing_starts_a_life_of_its_own()
    {
        await using var run = await Watching.Begin(string.Format(Heartbeats, ""), timers: 1);
        await run.Send("Expect", new Tick(1) { Payload = "bed-1", Expires = Deadline.After(TimeSpan.FromMinutes(1)) });

        await run.Advance(16 * Minute);
        var missing = await run.WaitForMissing(1);

        await Assert.That(missing[0].Parent!.Expires).IsNotNull();
        await Assert.That(missing[0].Expires).IsNull(); // not its parent's deadline (Q379)
    }

    [Test]
    public async Task Nothing_is_missing_when_the_pipeline_finishes()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=2
                Expect every=1h
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink")).IsEmpty();
    }

    [Test]
    public async Task A_live_change_of_time_keeps_the_keys_and_a_new_key_starts_afresh()
    {
        var time = new FakeTime();
        await using var live = TestRun.BeginLive(string.Format(Heartbeats, ""), time);
        var watching = new Watching(time, live.Run, live.Pipeline.Pipeline);
        await watching.WaitForTimers(1);
        await watching.Send("Expect", Beat("bed-1"));
        await watching.Advance(10 * Minute);

        var change = await live.Pipeline.ChangeAsync(string.Format(Heartbeats.Replace("every=15m", "every=30m", StringComparison.Ordinal), ""));
        await Assert.That(change.Applied).IsTrue();
        await watching.Advance(10 * Minute);
        await watching.Settle();
        await Assert.That(watching.Missing).IsEmpty();
        await watching.Advance(11 * Minute);
        await watching.WaitForMissing(1);

        await watching.Send("Expect", Beat("bed-1"));
        change = await live.Pipeline.ChangeAsync(string.Format(Heartbeats.Replace("every=15m", "every=30m", StringComparison.Ordinal).Replace("msg.Payload", "msg.Count", StringComparison.Ordinal), ""));
        await Assert.That(change.Applied).IsTrue();
        await watching.Advance(TimeSpan.FromHours(2));
        await watching.Settle();
        await Assert.That(watching.Missing.Count).IsEqualTo(1); // bed-1 was forgotten with the old key
    }

    [Test]
    [Arguments("Expect by msg.Payload every=15m within=1h", "takes every= for a key that goes quiet, or after= and within= for a follow-up, not both")]
    [Arguments("Expect by msg.Payload", "needs every=, as in Expect by msg.Topic every=15m")]
    [Arguments("Expect by msg.Payload within=1h", "needs after= with within=")]
    [Arguments("Expect by msg.Payload after=Clock", "needs within= with after=")]
    [Arguments("Expect every=15m keys=\"a\"", "takes keys= only with by")]
    [Arguments("Expect by msg.Payload after=Clock within=1h keys=\"a\"", "takes keys= only with every=")]
    [Arguments("Expect by msg.Payload after=Clok within=1h", "There's no module called Clok for after. Did you mean 'Clock'?")]
    [Arguments("Expect by msg.Payload every=0s", "every must be longer than zero")]
    public async Task Expect_mistakes_say_what_they_are(string line, string expected)
    {
        var run = await TestRun.Start($"Interval 1ms count=1 as Clock\n    {line}\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task Interval_ticks_by_the_pipelines_clock()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("""
            Interval 1h
                Sink
            """, time: time);
        await Wait.Until(() => time.TimerCount == 1 && running.Run.At("Sink").Count == 1);

        time.Advance(TimeSpan.FromHours(3));

        await Wait.Until(() => running.Run.At("Sink").Count == 4);
        await Task.Delay(30);
        await Assert.That(running.Run.At("Sink").Cast<Tick>().Select(t => t.Count)).IsEquivalentTo([1L, 2L, 3L, 4L]);
    }

    // A pipeline running under a fake clock, with what Expect has emitted.
    [Test]
    public async Task After_a_standby_takeover_standby_grace_holds_what_fell_due_and_reports_only_what_still_doesnt_come()
    {
        // Q576: the pipeline runs here as a group's leader, in term 3; for 5 minutes, a key due is held, not reported.
        using var folder = new TemporaryFolder();
        var state = new StateSettings { Folder = folder.Path, Sync = false, ClockSynchronised = () => true };
        await using var run = await Watching.Begin("""
            defaults
                standby = on
                standby-grace = 5m
            Interval 1d
                Where false
                    Expect by msg.Payload every=2m
                        Sink
            """, timers: 1, state, new Leading(3));
        await run.Send("Expect", Beat("bed-1"));
        await run.Send("Expect", Beat("bed-2"));

        await run.Advance(3 * Minute);
        await run.Settle();
        await Assert.That(run.Missing).IsEmpty().Because("both fell due in the grace");
        await run.Advance(1.5 * Minute);
        await run.Send("Expect", Beat("bed-1")); // at 4.5 minutes: in time, so not reported

        await run.Advance(Minute);
        var missing = await run.WaitForMissing(1);
        await Assert.That(missing.Select(m => m.Key)).IsEquivalentTo(["bed-2"]);
        await Assert.That(missing[0].Due).IsEqualTo(FakeTime.Start.UtcDateTime + 2 * Minute).Because("it says when it was due");
    }

    // A group that this daemon leads, in a term: the pipeline runs at once.
    private sealed class Leading(long term) : IStandbyGroup
    {
        public Task<StandbyLease> ActiveAsync(string pipeline, StateSettings settings, CancellationToken cancellationToken) =>
            Task.FromResult<StandbyLease>(new Held(term));

        public string? Describe(string pipeline) => null;

        private sealed class Held(long term) : StandbyLease
        {
            public override long? Term => term;

            public override CancellationToken Lost => CancellationToken.None;

            public override string? LostBecause => null;

            public override void Serve(StateFeed feed)
            {
            }

            public override void Dispose()
            {
            }
        }
    }

    private sealed class Watching(FakeTime time, TestRun run, Pipeline pipeline, IAsyncDisposable? running = null) : IAsyncDisposable
    {
        private long _reachedExpect;

        public static async Task<Watching> Begin(string text, int timers, StateSettings? state = null, IStandbyGroup? standby = null)
        {
            var time = new FakeTime();
            var running = TestRun.Begin(text, time: time, state: state, standby: standby);
            var watching = new Watching(time, running.Run, running.Pipeline, running);
            await watching.WaitForTimers(timers);
            await running.Quiet(); // Expect sets its timer as it starts, and again once the Interval's first tick reaches it
            return watching;
        }

        public string Output => run.Output.ToString();

        public IReadOnlyList<Missing> Missing => At<Missing>();

        public IReadOnlyList<T> At<T>() where T : Message => [.. run.At("Sink").OfType<T>()];

        // Until the modules have set their timers: the Interval's, and Expect's when its clock starts with the pipeline.
        public Task WaitForTimers(int count) => Wait.Until(() => time.TimerCount >= count);

        /// <summary>Sends a message in to a module, and waits until Expect has handled what it led to.</summary>
        public async Task Send(string module, Message message, int reachingExpect = 1)
        {
            pipeline.Inject(pipeline.Modules.Single(m => m.IsCalled(module)), message);
            _reachedExpect += reachingExpect;
            await Settle();
        }

        public async Task Settle()
        {
            var expect = pipeline.Modules.Single(m => m.Verb == "Expect");
            await Wait.Until(() => pipeline.GetStats(expect) is var stats && stats.Handled + stats.Failed >= _reachedExpect);
            await Quiet();
        }

        public async Task Advance(TimeSpan by)
        {
            time.Advance(by);
            await Quiet();
        }

        // Until a flush the clock started, which runs between messages, on its own, has finished.
        private Task Quiet() => Wait.For(pipeline.WhenQuietAsync());

        public async Task<IReadOnlyList<Missing>> WaitForMissing(int count)
        {
            await Wait.Until(() => Missing.Count >= count);
            return Missing;
        }

        public async ValueTask DisposeAsync()
        {
            if (running is not null)
                await running.DisposeAsync();
        }
    }
}

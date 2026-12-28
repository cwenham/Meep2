using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Periods and flushes longer than .NET's timers can wait, about 49.7 days.</summary>
public class LongWaitTests
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private static StateSettings In(TemporaryFolder temp) => new()
    {
        Folder = Path.Combine(temp.Path, "p"),
        Sync = false,
        Flush = Day,
        ClockSynchronised = () => true,
    };

    private static IReadOnlyList<Tick> Ticks(TestRun run) => [.. run.At("Sink").OfType<Tick>()];

    // Sink takes errors as it does any message, so that's where a failed module's go.
    private static IEnumerable<string> Errors(TestRun run) => run.At("Sink").OfType<ErrorMessage>().Concat(run.Unhandled).Select(e => e.Error);

    private static DateTime After(TimeSpan wait) => FakeTime.Start.UtcDateTime + wait;

    // Until it has ticked this many times, and has set its timer for the next.
    private static async Task Ticked(FakeTime time, TestRun run, int ticks, int timers = 1)
    {
        await Wait.Until(() => Ticks(run).Count >= ticks);
        await Wait.Until(() => time.TimerCount >= timers);
    }

    // Moves the clock on to just before the next tick, which mustn't come, and then to it.
    private static async Task NextTickAfter(TimeSpan wait, FakeTime time, TestRun run, int timers = 1)
    {
        var had = Ticks(run).Count;
        time.Advance(wait - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        await Assert.That(Ticks(run).Count).IsEqualTo(had);
        time.Advance(TimeSpan.FromSeconds(1));
        await Ticked(time, run, had + 1, timers);
    }

    [Test]
    public async Task An_interval_longer_than_a_timer_can_wait_ticks_on_time()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 60d\n    Sink", time: time);
        await Ticked(time, running.Run, 1);
        await NextTickAfter(60 * Day, time, running.Run);
        await NextTickAfter(60 * Day, time, running.Run);

        await Assert.That(Ticks(running.Run).Select(t => t.Count)).IsEquivalentTo(new long[] { 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Ticks(running.Run).Select(t => t.Due))
            .IsEquivalentTo(new[] { After(TimeSpan.Zero), After(60 * Day), After(120 * Day) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Errors(running.Run)).IsEmpty();
    }

    [Test]
    public async Task A_long_interval_ticks_for_each_period_the_clock_is_moved_past_at_once()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 60d\n    Sink", time: time);
        await Ticked(time, running.Run, 1);
        time.Advance(200 * Day);
        await Ticked(time, running.Run, 4);
        await Assert.That(Ticks(running.Run).Select(t => t.Due))
            .IsEquivalentTo(new[] { After(TimeSpan.Zero), After(60 * Day), After(120 * Day), After(180 * Day) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_long_interval_stops_at_its_count()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 60d count=2\n    Sink", time: time);
        await Ticked(time, running.Run, 1);
        await NextTickAfter(60 * Day, time, running.Run, timers: 0);
        await Wait.Until(() => time.TimerCount == 0);
        await Assert.That(Ticks(running.Run)).Count().IsEqualTo(2);
    }

    [Test]
    public async Task A_long_interval_runs_on_the_systems_clock()
    {
        await using var running = TestRun.Begin("Interval 1000d\n    Sink");
        await Wait.Until(() => Ticks(running.Run).Count >= 1);
        await Task.Delay(300);
        await Assert.That(Errors(running.Run)).IsEmpty();
        await Assert.That(Ticks(running.Run)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_long_interval_keeps_its_schedule_after_a_restart()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        await using (var first = TestRun.Begin("Interval 100d\n    Sink", time: time, state: In(temp)))
            await Ticked(time, first.Run, 1, timers: 2); // the store's and the Interval's
        time.Advance(10 * Day);

        // 90 days are left, still more than a timer can wait.
        await using var second = TestRun.Begin("Interval 100d\n    Sink", time: time, state: In(temp));
        await Wait.Until(() => time.TimerCount >= 2);
        await NextTickAfter(90 * Day, time, second.Run, timers: 2);
        await NextTickAfter(100 * Day, time, second.Run, timers: 2);
        await Assert.That(Ticks(second.Run).Select(t => t.Count)).IsEquivalentTo(new long[] { 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Ticks(second.Run)[0].Due).IsEqualTo(After(100 * Day));
        await Assert.That(Errors(second.Run)).IsEmpty();
    }

    [Test]
    public async Task An_interval_changes_between_short_and_long_periods_while_it_runs()
    {
        var time = new FakeTime();
        await using var live = TestRun.BeginLive("Interval 1m\n    Sink", time);
        await Ticked(time, live.Run, 1);
        await NextTickAfter(TimeSpan.FromMinutes(1), time, live.Run);

        // A new period counts from the change, whichever kind it was before.
        await Assert.That((await live.Pipeline.ChangeAsync("Interval 60d\n    Sink")).Applied).IsTrue();
        await NextTickAfter(60 * Day, time, live.Run);
        time.Advance(30 * Day);
        await Assert.That((await live.Pipeline.ChangeAsync("Interval 70d\n    Sink")).Applied).IsTrue();
        await NextTickAfter(70 * Day, time, live.Run);
        await Assert.That((await live.Pipeline.ChangeAsync("Interval 1m\n    Sink")).Applied).IsTrue();
        await NextTickAfter(TimeSpan.FromMinutes(1), time, live.Run);
        await Assert.That(Ticks(live.Run).Select(t => t.Count)).IsEquivalentTo(new long[] { 1, 2, 3, 4, 5 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Errors(live.Run)).IsEmpty();
    }

    [Test]
    public async Task A_batch_waits_longer_than_a_timer_can()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 40d\n    Batch within=60d\n        Sink", time: time);
        await Wait.Until(() => time.TimerCount >= 2); // the Interval's and the Batch's
        time.Advance(40 * Day);
        await Task.Delay(50);
        await Assert.That(running.Run.At("Sink").OfType<Batched>()).IsEmpty();
        time.Advance(20 * Day);
        await Wait.Until(() => running.Run.At("Sink").OfType<Batched>().Any());
        await Assert.That(Errors(running.Run)).IsEmpty();
    }

    [Test]
    public async Task A_batch_waits_longer_than_a_timer_can_on_the_systems_clock()
    {
        await using var running = TestRun.Begin("Interval 1d\n    Batch within=60d\n        Sink");
        await Task.Delay(300);
        await Assert.That(Errors(running.Run)).IsEmpty();
    }

    [Test]
    public async Task Expect_waits_longer_than_a_timer_can()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 1000d\n    Expect every=60d\n        Sink", time: time);
        // Not only until both have set timers: Expect sets one as it starts, and again once the first tick reaches it.
        await running.Quiet();
        time.Advance(59 * Day);
        await Task.Delay(50);
        await Assert.That(running.Run.At("Sink").OfType<Missing>()).IsEmpty();
        time.Advance(Day);
        await Wait.Until(() => running.Run.At("Sink").OfType<Missing>().Any());
        await Assert.That(running.Run.At("Sink").OfType<Missing>().First().Due).IsEqualTo(After(60 * Day));
        await Assert.That(Errors(running.Run)).IsEmpty();
    }
}

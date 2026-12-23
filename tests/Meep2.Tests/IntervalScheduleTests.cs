using Meep2.Cli;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Interval with a schedule of times (interval-calendar.md, Q733–Q746), under a fake clock.</summary>
public class IntervalScheduleTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static DateTime At(int hour, int minute) => new(2026, 12, 3, hour, minute, 0, DateTimeKind.Utc);

    private static StateSettings In(TemporaryFolder temp) => new()
    {
        Folder = Path.Combine(temp.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = () => true,
    };

    private static IReadOnlyList<Tick> Ticks(TestRun run) => [.. run.At("Sink").OfType<Tick>()];

    // Moves the clock on a minute at a time, as each wait is set, the way a schedule looks at it.
    private static async Task Minutes(FakeTime time, int minutes, int timers = 1)
    {
        for (var i = 0; i < minutes; i++)
        {
            await Wait.Until(() => time.TimerCount >= timers);
            time.Advance(Minute);
        }
    }

    [Test]
    public async Task A_schedule_waits_for_its_first_time_and_each_tick_says_when_it_was_due()
    {
        // The fake clock starts at 09:00 UTC on Thursday 3 December 2026.
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval \"at 09:03 and 09:05\" zone=UTC\n    Sink", time: time);
        await Task.Delay(100);
        await Assert.That(Ticks(running.Run)).IsEmpty();

        await Minutes(time, 5);
        await Wait.Until(() => Ticks(running.Run).Count >= 2);
        var ticks = Ticks(running.Run);
        await Assert.That(ticks.Select(t => t.Count)).IsEquivalentTo(new long[] { 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ticks.Select(t => t.Due)).IsEquivalentTo(new[] { At(9, 3), At(9, 5) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // It said what it was waiting for when it started, once (Q790).
        await Assert.That(running.Run.Notices.Where(n => n.Contains("waits until", StringComparison.Ordinal)))
            .IsEquivalentTo(new[] { "Interval #1 waits until Thu 3 Dec 09:03 (UTC)" });
    }

    [Test]
    public async Task A_schedule_says_when_it_wont_tick_again()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval \"07:00 daily until 2026-12-01\" zone=UTC\n    Sink", time: time);
        await Wait.Until(() => running.Run.Notices.Any(n => n.Contains("won't tick again", StringComparison.Ordinal)));
        await Assert.That(running.Run.Notices).Contains("Interval #1 won't tick again: its last day was 1 Dec 2026");
    }

    [Test]
    public async Task A_period_ticks_at_once_and_says_when()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 1m\n    Sink", time: time);
        await Wait.Until(() => Ticks(running.Run).Count >= 1);
        await Assert.That(Ticks(running.Run)[0].Due).IsEqualTo(At(9, 0));
    }

    private static async Task<IReadOnlyList<Tick>> TicksAfterRestart(string text, TimeSpan away, bool thenNext)
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        await using (var first = TestRun.Begin(text, time: time, state: In(temp)))
        {
            await Minutes(time, 3, timers: 2); // the store's and the Interval's
            await Wait.Until(() => Ticks(first.Run).Count >= 3);
        }
        time.Advance(away);
        await using var second = TestRun.Begin(text, time: time, state: In(temp));
        await Task.Delay(100);
        if (thenNext)
        {
            var had = Ticks(second.Run).Count;
            await Wait.Until(() => time.TimerCount >= 2);
            time.Advance(Minute / 2);
            await Wait.Until(() => Ticks(second.Run).Count > had);
        }
        await Task.Delay(50);
        return Ticks(second.Run);
    }

    [Test]
    public async Task After_a_restart_a_schedule_ticks_once_for_what_it_missed()
    {
        // Ticks at 09:01, 09:02 and 09:03, then away until 09:13:30: ten missed, so one tick numbered 13, due 09:13.
        var ticks = await TicksAfterRestart("Interval \"every 1m\" zone=UTC\n    Sink", 10.5 * Minute, thenNext: true);
        await Assert.That(ticks.Select(t => t.Count)).IsEquivalentTo(new long[] { 13, 14 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ticks.Select(t => t.Due)).IsEquivalentTo(new[] { At(9, 13), At(9, 14) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Missed_within_leaves_out_ticks_missed_too_long_ago()
    {
        // Back at 09:13:30; only 09:11, 09:12 and 09:13 are within three minutes (Q737).
        var all = await TicksAfterRestart("Interval \"every 1m\" zone=UTC missed=all missed-within=3m\n    Sink", 10.5 * Minute, thenNext: false);
        await Assert.That(all.Select(t => t.Count)).IsEquivalentTo(new long[] { 11, 12, 13 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // None within ten seconds: no tick for what was missed, and the next on time, numbered as if none were missed.
        var one = await TicksAfterRestart("Interval \"every 1m\" zone=UTC missed-within=10s\n    Sink", 10.5 * Minute, thenNext: true);
        await Assert.That(one.Select(t => t.Count)).IsEquivalentTo(new long[] { 14 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_new_schedule_works_out_its_next_time_afresh_and_carries_on_the_count()
    {
        var time = new FakeTime();
        await using var live = TestRun.BeginLive("Interval \"at 09:01 and 09:30\" zone=UTC\n    Sink", time);
        await Minutes(time, 1);
        await Wait.Until(() => Ticks(live.Run).Count >= 1);

        // At 09:01, changed to tick at 09:03: the next is 09:03, numbered 2 (Q746).
        var change = await live.Pipeline.ChangeAsync("Interval \"at 09:03 and 09:30\" zone=UTC\n    Sink");
        await Assert.That(change.Applied).IsTrue();
        await Minutes(time, 2);
        await Wait.Until(() => Ticks(live.Run).Count >= 2);
        var ticks = Ticks(live.Run);
        await Assert.That(ticks.Select(t => t.Count)).IsEquivalentTo(new long[] { 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ticks[1].Due).IsEqualTo(At(9, 3));
        await Assert.That(live.Run.Notices).Contains("Interval #1 waits until Thu 3 Dec 09:03 (UTC)");
    }

    [Test]
    public async Task Interval_refuses_a_clock_written_as_a_duration_and_points_at_the_word_it_cant_read()
    {
        var clock = await TestRun.Start("Interval 07:00\n    Sink", run: false);
        await Assert.That(clock.Diagnostics).Contains("(1,10): error: 07:00 here would mean every 7h, not a time of day.");

        var misspelt = await TestRun.Start("Interval \"07:00 on wendesday\"\n    Sink", run: false);
        await Assert.That(misspelt.Diagnostics).Contains("(1,20): error: Expected a day");

        var zone = await TestRun.Start("Interval \"07:00\" zone=\"Mars/Olympus\"\n    Sink", run: false);
        await Assert.That(zone.Diagnostics).Contains("There's no time zone called Mars/Olympus.");

        var period = await TestRun.Start("Interval 5m zone=UTC count=1\n    Sink", run: false);
        await Assert.That(period.Diagnostics).Contains("warning: zone= only changes a schedule of times");
    }

    [Test]
    public async Task Week_start_is_set_under_defaults_and_said_where_it_matters()
    {
        var sunday = await TestRun.Start("defaults\n    week-start = sunday\nInterval \"every other week on Sun and Mon at 09:00\" zone=UTC\n    Sink", run: false);
        await Assert.That(sunday.Diagnostics).IsEqualTo("");
        await Assert.That(sunday.Result.Pipeline!.Options.WeekStart).IsEqualTo(DayOfWeek.Sunday);
        await sunday.Result.Pipeline.DisposeAsync();

        var wrong = await TestRun.Start("defaults\n    week-start = someday\nInterval 1m\n    Sink", run: false);
        await Assert.That(wrong.Diagnostics).Contains("week-start needs a day of the week, as in week-start = sunday.");

        using var folder = new TemporaryFolder();
        var both = folder.Write("both.meep", "defaults\n    week-start = sunday\nInterval \"every other week on Sun and Mon at 09:00\" zone=UTC\n    WriteLine \"on\"\n");
        var plain = folder.Write("plain.meep", "Interval \"every other week on Sun and Mon at 09:00\" zone=UTC\n    WriteLine \"on\"\nInterval \"every other Thursday at 10:00\" zone=UTC\n    WriteLine \"bins\"\n");
        var output = new StringWriter();
        await MeepCommand.RunAsync(["check", both, plain], output, new StringWriter(), folder.Path, CancellationToken.None);
        var said = output.ToString();
        await Assert.That(said).Contains($"{both}(3): Interval #1: Which days tick together every 2 weeks depends on where weeks start: here, Sunday to Saturday, as week-start under defaults says.");
        await Assert.That(said).Contains($"{plain}(1): Interval #1: Which days tick together every 2 weeks depends on where weeks start: here, Monday to Sunday. To change it, write week-start under defaults, as in week-start = sunday.");
        await Assert.That(said).DoesNotContain($"{plain}(3): Interval #2: Which days");
    }

    [Test]
    public async Task Meep_check_says_when_a_schedule_ticks_next()
    {
        using var folder = new TemporaryFolder();
        var good = folder.Write("lights.meep", "Interval \"07:00 on weekdays\" zone=UTC\n    WriteLine \"on\"\n");
        var bad = folder.Write("bad.meep", "Interval 07:00\n    WriteLine \"on\"\n");
        var output = new StringWriter();

        var code = await MeepCommand.RunAsync(["check", good, bad], output, new StringWriter(), folder.Path, CancellationToken.None);

        await Assert.That(code).IsEqualTo(1);
        await Assert.That(output.ToString()).Contains($"{good}(1): Interval #1: Next: ");
        await Assert.That(output.ToString()).Contains("07:00 (UTC).");
        await Assert.That(output.ToString()).Contains("error: 07:00 here would mean every 7h");
    }
}

using Meep2.SDK.Modules;
using Meep2.SDK.Scheduling;

namespace Meep2.Tests;

/// <summary>Reading schedules and the times they name (interval-calendar.md, Q733–Q746).</summary>
public class ScheduleTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    // The first few times a schedule names after a time, in UTC.
    private static List<DateTime> Times(string text, DateTime after, int count, TimeZoneInfo? zone = null, DateTime? anchor = null) =>
        [.. Schedule.Parse(text, null).In(zone ?? London, anchor ?? after).After(after).Take(count)];

    private static TextFormatException Refused(string text) => Assert.Throws<TextFormatException>(() => Schedule.Parse(text, null));

    [Test]
    public async Task A_time_on_weekdays_skips_the_weekend()
    {
        // Friday 18 December 2026, noon: the next is Monday's.
        var times = Times("07:00 on weekdays", Utc(2026, 12, 18, 12), 3);
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2026, 12, 21, 7), Utc(2026, 12, 22, 7), Utc(2026, 12, 23, 7) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Every_other_Thursday_counts_from_the_first_Thursday_on_or_after_its_start()
    {
        // 1 January 2027 is a Friday, so the first is 7 January, not 14 January as iCalendar would have it (Q740).
        var times = Times("every other Thursday at 10am beginning Jan 1st, 2027", Utc(2026, 12, 21), 3);
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2027, 1, 7, 10), Utc(2027, 1, 21, 10), Utc(2027, 2, 4, 10) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Every_other_without_a_start_counts_from_its_anchor()
    {
        // Anchored on Wednesday 23 December 2026: the first Thursday after is the 24th, then every other one.
        var times = Times("every other Thursday at 10:00", Utc(2026, 12, 23, 12), 3, anchor: Utc(2026, 12, 23, 12));
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2026, 12, 24, 10), Utc(2027, 1, 7, 10), Utc(2027, 1, 21, 10) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // Asked later, it still counts from the anchor.
        var later = Schedule.Parse("every other Thursday at 10:00", null).In(London, Utc(2026, 12, 23, 12)).Next(Utc(2026, 12, 25));
        await Assert.That(later).IsEqualTo(Utc(2027, 1, 7, 10));
    }

    [Test]
    public async Task Where_weeks_start_decides_which_days_tick_together()
    {
        // From Sunday 3 January 2027 (Q789). Weeks from Monday put that Sunday and Monday in different weeks.
        var schedule = Schedule.Parse("every other week on Sun and Mon at 09:00 from 2027-01-03", null);
        var monday = schedule.In(TimeZoneInfo.Utc).After(Utc(2027, 1, 1)).Take(4).ToList();
        await Assert.That(monday).IsEquivalentTo(new[] { Utc(2027, 1, 3, 9), Utc(2027, 1, 11, 9), Utc(2027, 1, 17, 9), Utc(2027, 1, 25, 9) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var sunday = schedule.In(TimeZoneInfo.Utc, weekStart: DayOfWeek.Sunday).After(Utc(2027, 1, 1)).Take(4).ToList();
        await Assert.That(sunday).IsEquivalentTo(new[] { Utc(2027, 1, 3, 9), Utc(2027, 1, 4, 9), Utc(2027, 1, 17, 9), Utc(2027, 1, 18, 9) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // And the other way round: weeks from Sunday split a weekend.
        var weekends = Schedule.Parse("every other weekend at 09:00 from 2027-01-02", null);
        await Assert.That(weekends.In(TimeZoneInfo.Utc).After(Utc(2027, 1, 1)).Take(4).ToList())
            .IsEquivalentTo(new[] { Utc(2027, 1, 2, 9), Utc(2027, 1, 3, 9), Utc(2027, 1, 16, 9), Utc(2027, 1, 17, 9) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(weekends.In(TimeZoneInfo.Utc, weekStart: DayOfWeek.Sunday).After(Utc(2027, 1, 1)).Take(3).ToList())
            .IsEquivalentTo(new[] { Utc(2027, 1, 2, 9), Utc(2027, 1, 10, 9), Utc(2027, 1, 16, 9) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        await Assert.That(schedule.DependsOnWeekStart).IsTrue();
        await Assert.That(Schedule.Parse("every other Thursday at 10:00", null).DependsOnWeekStart).IsFalse();
        await Assert.That(Schedule.Parse("07:00 on weekdays", null).DependsOnWeekStart).IsFalse();
    }

    [Test]
    public async Task Every_two_weeks_without_days_ticks_on_the_anchors_day()
    {
        var times = Times("every 2 weeks at 10:00", Utc(2026, 12, 21, 9), 3, anchor: Utc(2026, 12, 21, 9));
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2026, 12, 21, 10), Utc(2027, 1, 4, 10), Utc(2027, 1, 18, 10) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_step_ticks_through_its_window_and_includes_its_end()
    {
        var times = Times("every 15m between 09:00 and 17:00 on weekdays", Utc(2026, 12, 18, 16, 40), 4);
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2026, 12, 18, 16, 45), Utc(2026, 12, 18, 17), Utc(2026, 12, 21, 9), Utc(2026, 12, 21, 9, 15) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Days_of_the_month_and_nth_weekdays()
    {
        await Assert.That(Times("at 09:00 on the last day of the month", Utc(2027, 1, 1), 2, TimeZoneInfo.Utc))
            .IsEquivalentTo(new[] { Utc(2027, 1, 31, 9), Utc(2027, 2, 28, 9) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Times("on the first Monday at 08:30", Utc(2027, 1, 1), 2, TimeZoneInfo.Utc))
            .IsEquivalentTo(new[] { Utc(2027, 1, 4, 8, 30), Utc(2027, 2, 1, 8, 30) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Times("noon on the 1st and 15th in Jun, Jul and Aug", Utc(2027, 1, 1), 3, TimeZoneInfo.Utc))
            .IsEquivalentTo(new[] { Utc(2027, 6, 1, 12), Utc(2027, 6, 15, 12), Utc(2027, 7, 1, 12) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Times("on the last Friday at 17:00", Utc(2027, 1, 1), 1, TimeZoneInfo.Utc))
            .IsEquivalentTo(new[] { Utc(2027, 1, 29, 17) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task It_stops_after_until()
    {
        var times = Times("07:00 daily from 2027-01-01 until 2027-01-02", Utc(2026, 12, 1), 5, TimeZoneInfo.Utc);
        await Assert.That(times).IsEquivalentTo(new[] { Utc(2027, 1, 1, 7), Utc(2027, 1, 2, 7) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_time_the_clocks_skip_ticks_when_they_land_and_one_they_repeat_ticks_once()
    {
        // London's clocks go forward at 01:00 on 28 March 2027, so 01:30 doesn't happen: it ticks at 02:00 BST (Q739).
        var spring = Times("at 01:30", Utc(2027, 3, 27, 12), 2);
        await Assert.That(spring).IsEquivalentTo(new[] { Utc(2027, 3, 28, 1), Utc(2027, 3, 29, 0, 30) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // They go back at 02:00 on 31 October 2027, so 01:30 happens twice: it ticks the first time, at 00:30 UTC.
        var autumn = Times("at 01:30", Utc(2027, 10, 30, 12), 2);
        await Assert.That(autumn).IsEquivalentTo(new[] { Utc(2027, 10, 31, 0, 30), Utc(2027, 11, 1, 1, 30) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_step_is_elapsed_time_through_a_clock_change()
    {
        var times = Times("every 15m", Utc(2027, 3, 28, 0, 30), 4);
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).Distinct().ToList();
        await Assert.That(gaps).IsEquivalentTo(new[] { TimeSpan.FromMinutes(15) });
    }

    [Test]
    public async Task A_duration_is_a_plain_period_and_one_written_as_a_clock_is_refused()
    {
        var period = Schedule.Parse("5m", null);
        await Assert.That(period.Period).IsEqualTo(TimeSpan.FromMinutes(5));
        await Assert.That(Schedule.FromDuration(TimeSpan.FromMinutes(5), "5m").Period).IsEqualTo(TimeSpan.FromMinutes(5));

        var clock = Assert.Throws<FormatException>(() => Schedule.FromDuration(TimeSpan.FromHours(7), "07:00"));
        await Assert.That(clock.Message).StartsWith("07:00 here would mean every 7h, not a time of day.");

        // In quotes, it's a time of day.
        await Assert.That(Schedule.Parse("07:00", null).Times).IsEquivalentTo(new[] { new TimeOnly(7, 0) });
    }

    [Test]
    public async Task A_period_counts_and_skips_without_listing()
    {
        var table = Schedule.OfPeriod(TimeSpan.FromMinutes(1)).In(TimeZoneInfo.Utc, Utc(2027, 1, 1));
        await Assert.That(table.Count(Utc(2027, 1, 1), Utc(2027, 1, 1, 0, 10).AddSeconds(30))).IsEqualTo(10);
        await Assert.That(table.Skip(Utc(2027, 1, 1), 10)).IsEqualTo(Utc(2027, 1, 1, 0, 10));
        await Assert.That(table.Count(Utc(2027, 1, 1), Utc(2028, 1, 1), most: 5)).IsEqualTo(5);
    }

    [Test]
    public async Task Mistakes_say_where_they_are()
    {
        var misspelt = Refused("07:00 on wendesday");
        await Assert.That(misspelt.Start).IsEqualTo(9);
        await Assert.That(misspelt.Length).IsEqualTo(9);
        await Assert.That(misspelt.Message).EndsWith("Did you mean Wednesday?");

        var bare = Refused("at 9 on weekdays");
        await Assert.That(bare.Message).IsEqualTo("9 needs am or pm, or minutes, as in 9am or 9:00.");
        await Assert.That(bare.Start).IsEqualTo(3);

        await Assert.That(Refused("from 01/02/2027").Message).Contains("could mean different days in different countries");
        await Assert.That(Refused("from Jan 1st").Message).IsEqualTo("A date needs its year, as in Jan 1st, 2027.");
        await Assert.That(Refused("every 15m at 07:00").Message).Contains("can't also give times with at");
        await Assert.That(Refused("between 09:00 and 17:00").Message).Contains("needs a step");
        await Assert.That(Refused("on the 31st in February").Message).Contains("never ticks");
        await Assert.That(Refused("every 30m between 22:00 and 02:00").Message).IsEqualTo(
            "between 22:00 and 02:00 ends before it starts. A window can't cross midnight: write it as two Intervals, " +
            "\"every 30m between 22:00 and 23:30\" and \"every 30m between 00:00 and 02:00\", each with the days it's for.");
        await Assert.That(Refused("every 45m between 22:00 and 01:00").Message).Contains("\"every 45m between 22:00 and 23:30\"");
        await Assert.That(Refused("every 15m between 09:00 and 09:00").Message).Contains("no time at all");
        await Assert.That(Refused("at 07:00 at 19:00").Message).Contains("Give them all together");
        await Assert.That(Refused("07:00 on weekdays dayly").Message).EndsWith("Did you mean daily?");
    }

    [Test]
    public async Task Summaries_are_short()
    {
        await Assert.That(Schedule.Parse("07:00 on weekdays", null).Summary()).IsEqualTo("07:00 Mon–Fri");
        await Assert.That(Schedule.Parse("every 15m between 09:00 and 17:00 on weekdays", null).Summary()).IsEqualTo("every 15m 09:00–17:00 Mon–Fri");
        await Assert.That(Schedule.Parse("every other Thursday at 10am beginning Jan 1st, 2027", null).Summary()).IsEqualTo("every 2 weeks: 10:00 Thu from 1 Jan 2027");
        await Assert.That(Schedule.Parse("at noon on the last day in Jun, Jul and Aug", null).Summary()).IsEqualTo("12:00 last day Jun–Aug");
    }
}

namespace Meep2.SDK.Scheduling;

/// <summary>
/// The times a <see cref="Schedule"/> names in a time zone, in UTC: <see cref="Next"/> gives the first after a time,
/// <see cref="After"/> all of them in order. Made by <see cref="Schedule.In"/>.
/// </summary>
/// <remarks>
/// Clock changes follow cron (Q739): a time of day that doesn't happen, as 02:30 when the clocks go forward, ticks at
/// the first time after it that does; one that happens twice ticks once, the first time. A step such as every 15m is
/// elapsed time, carrying on through a change. "Every other" and the like count from the first time on or after
/// <see cref="Schedule.From"/>, or after the anchor (Q740), in weeks that start on <see cref="WeekStart"/>, Monday
/// unless given (Q789). A schedule counted in weeks, months or years that names no
/// days ticks on the anchor's day: the same day of the week, of the month, or of the year.
/// </remarks>
public sealed class Timetable
{
    // How far ahead to look for the next time before giving up: past any leap-year rule.
    private const int MostDays = 366 * 9;

    private readonly Schedule _schedule;
    private DateTime? _anchor;
    private DateOnly? _anchorDay;
    private DateOnly? _firstDay;
    private bool _firstFound;

    internal Timetable(Schedule schedule, TimeZoneInfo zone, DateTime? anchor, DayOfWeek weekStart)
    {
        ArgumentNullException.ThrowIfNull(zone);
        _schedule = schedule;
        Zone = zone;
        WeekStart = weekStart;
        _anchor = schedule.From is { } from ? ToUtc(from, TimeOnly.MinValue) : anchor is { } given ? Utc(given) : null;
    }

    /// <summary>The time zone its times of day are in.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>The day its weeks start on, for counting every n weeks (Q789).</summary>
    public DayOfWeek WeekStart { get; }

    /// <summary>
    /// The first time it names after <paramref name="after"/>, in UTC, or null if there's none: it has passed its
    /// <c>until</c>, or no day fits.
    /// </summary>
    /// <param name="after">A time in UTC; the time returned is later than it.</param>
    public DateTime? Next(DateTime after)
    {
        after = Utc(after);
        if (_schedule.Period is not null)
            return Skip(after, 1);

        // Without a start, the first time asked about is the anchor, so "every other" counts from there.
        _anchor ??= after;
        if (after < _anchor.Value)
            after = _anchor.Value.AddTicks(-1);
        if (_schedule.Every > 1 && FirstDay() is null)
            return null;
        return Search(after, useStep: true);
    }

    /// <summary>
    /// How many times it names after <paramref name="after"/>, up to and including <paramref name="until"/>, counting
    /// no further than <paramref name="most"/>. Worked out without listing them for a plain period.
    /// </summary>
    public long Count(DateTime after, DateTime until, long most = long.MaxValue)
    {
        after = Utc(after);
        until = Utc(until);
        if (until <= after || most <= 0)
            return 0;
        if (_schedule.Period is { } period)
        {
            var anchor = _anchor ??= after;
            var count = FloorDiv((until - anchor).Ticks, period.Ticks) - FloorDiv((after - anchor).Ticks, period.Ticks);
            return Math.Min(count, most);
        }
        long n = 0;
        foreach (var time in After(after))
        {
            if (time > until || n >= most)
                break;
            n++;
        }
        return n;
    }

    /// <summary>The <paramref name="n"/>th time it names after <paramref name="after"/>, counting from 1, or null if there's none.</summary>
    public DateTime? Skip(DateTime after, long n)
    {
        after = Utc(after);
        if (n < 1)
            return after;
        if (_schedule.Period is { } period)
        {
            var anchor = _anchor ??= after;
            var index = FloorDiv((after - anchor).Ticks, period.Ticks) + n;
            var ticks = index > (DateTime.MaxValue - anchor).Ticks / period.Ticks ? DateTime.MaxValue.Ticks : anchor.Ticks + index * period.Ticks;
            return new DateTime(ticks, DateTimeKind.Utc);
        }
        DateTime? at = after;
        for (long i = 0; i < n && at is { } from; i++)
            at = Next(from);
        return at;
    }

    /// <summary>
    /// A time as people read it in its zone, such as "Mon 21 Dec 07:00", with the year when it isn't the year
    /// <paramref name="now"/> is in.
    /// </summary>
    /// <param name="time">The time, in UTC.</param>
    /// <param name="now">The time it's said at, in UTC.</param>
    public string Describe(DateTime time, DateTime now)
    {
        var local = ToLocal(Utc(time));
        var format = local.Year == ToLocal(Utc(now)).Year ? "ddd d MMM HH:mm" : "ddd d MMM yyyy HH:mm";
        return local.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>Every time it names after <paramref name="after"/>, in order, in UTC.</summary>
    public IEnumerable<DateTime> After(DateTime after)
    {
        var at = Utc(after);
        while (Next(at) is { } next)
        {
            yield return next;
            at = next;
        }
    }

    private DateTime? Search(DateTime after, bool useStep)
    {
        var day = DateOnly.FromDateTime(ToLocal(after));
        if (_schedule.From is { } from && day < from)
            day = from;
        for (var i = 0; i < MostDays; i++, day = day.AddDays(1))
        {
            if (_schedule.Until is { } until && day > until)
                return null;
            if (!Fits(day, useStep))
                continue;
            if (FirstOn(day, after) is { } time)
                return time;
        }
        return null;
    }

    // The day of the first time on or after the anchor, ignoring the step: where "every other" starts counting.
    private DateOnly? FirstDay()
    {
        if (!_firstFound)
        {
            _firstFound = true;
            _firstDay = Search(_anchor!.Value.AddTicks(-1), useStep: false) is { } first ? DateOnly.FromDateTime(ToLocal(first)) : null;
        }
        return _firstDay;
    }

    private DateOnly AnchorDay => _anchorDay ??= _schedule.From ?? DateOnly.FromDateTime(ToLocal(_anchor!.Value));

    private bool Fits(DateOnly day, bool useStep)
    {
        var s = _schedule;
        if (s.Months.Count > 0)
        {
            if (!s.Months.Contains(day.Month))
                return false;
        }
        else if (s.Unit == ScheduleUnit.Year && day.Month != AnchorDay.Month)
        {
            return false;
        }

        if (s.NamesDays)
        {
            var last = day.AddDays(1).Day == 1;
            var fits = s.Weekdays.Contains(day.DayOfWeek)
                || s.MonthDays.Contains(day.Day) || (last && s.MonthDays.Contains(-1))
                || s.NthWeekdays.Contains(new NthWeekday((day.Day - 1) / 7 + 1, day.DayOfWeek))
                || (day.AddDays(7).Month != day.Month && s.NthWeekdays.Contains(new NthWeekday(-1, day.DayOfWeek)));
            if (!fits)
                return false;
        }
        else if (s.Step is null)
        {
            var fits = s.Unit switch
            {
                ScheduleUnit.Week => day.DayOfWeek == AnchorDay.DayOfWeek,
                ScheduleUnit.Month or ScheduleUnit.Year => day.Day == AnchorDay.Day,
                _ => true,
            };
            if (!fits)
                return false;
        }

        if (!useStep || s.Every <= 1)
            return true;
        var first = FirstDay()!.Value;
        if (day < first)
            return false;
        var index = s.Unit switch
        {
            ScheduleUnit.Day => day.DayNumber - first.DayNumber,
            ScheduleUnit.Week => (StartOfWeek(day).DayNumber - StartOfWeek(first).DayNumber) / 7,
            ScheduleUnit.Month => (day.Year * 12 + day.Month) - (first.Year * 12 + first.Month),
            _ => day.Year - first.Year,
        };
        return index % s.Every == 0;
    }

    private DateOnly StartOfWeek(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek - (int)WeekStart + 7) % 7));

    // The first time on a day later than after, in UTC, or null if there's none that late.
    private DateTime? FirstOn(DateOnly day, DateTime after)
    {
        if (_schedule.Step is { } step)
        {
            var (start, end, inclusive) = _schedule.Window is { } window
                ? (ToUtc(day, window.From), ToUtc(day, window.To), true)
                : (ToUtc(day, TimeOnly.MinValue), ToUtc(day.AddDays(1), TimeOnly.MinValue), false);
            var time = after < start ? start : start + step * (FloorDiv((after - start).Ticks, step.Ticks) + 1);
            return (inclusive ? time <= end : time < end) ? time : null;
        }
        foreach (var time in _schedule.Times)
        {
            var utc = ToUtc(day, time);
            if (utc > after)
                return utc;
        }
        return null;
    }

    private DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Zone);

    // A time of day on a day in the zone, in UTC: moved on past a gap the clocks skip, and the first of two that repeat.
    private DateTime ToUtc(DateOnly day, TimeOnly time)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        for (var i = 0; i < 24 * 60 && Zone.IsInvalidTime(local); i++)
            local = new DateTime(local.Ticks - local.Ticks % TimeSpan.TicksPerMinute).AddMinutes(1);
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max() : Zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    private static DateTime Utc(DateTime time) => time.Kind switch
    {
        DateTimeKind.Utc => time,
        DateTimeKind.Local => time.ToUniversalTime(),
        _ => DateTime.SpecifyKind(time, DateTimeKind.Utc),
    };
}

using System.Globalization;
using System.Text;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Scheduling;

/// <summary>How often a calendar schedule's step counts: every n days, weeks, months or years.</summary>
public enum ScheduleUnit
{
    /// <summary>Days, from the first day it ticks.</summary>
    Day,

    /// <summary>Weeks, Monday to Sunday, from the week it first ticks.</summary>
    Week,

    /// <summary>Months, from the month it first ticks.</summary>
    Month,

    /// <summary>Years, from the year it first ticks.</summary>
    Year,
}

/// <summary>The nth given day of the week in a month, such as the first Monday (1) or the last Friday (-1).</summary>
/// <param name="Nth">1 to 5 from the start of the month, or -1 for the last.</param>
/// <param name="Day">The day of the week.</param>
public readonly record struct NthWeekday(int Nth, DayOfWeek Day);

/// <summary>
/// When something happens: either a plain period, as in <c>5m</c>, or times on a calendar written as a short phrase,
/// as in <c>"07:00 on weekdays"</c> or <c>"every other Thursday at 10am from Jan 1st, 2027"</c>
/// (interval-calendar.md, Q733–Q746). <see cref="In"/> gives the times it names in a time zone.
/// </summary>
/// <remarks>
/// The phrase is read by a small, fixed grammar, so the same words always mean the same times: clauses starting
/// <c>every</c>, <c>at</c>, <c>on</c>, <c>in</c>, <c>between … and …</c>, <c>from</c> and <c>until</c>, in any order,
/// each once. A calendar schedule without a time of day or a step of minutes ticks at midnight.
/// </remarks>
public sealed class Schedule : IParsable<Schedule>, IReadsDuration<Schedule>
{
    internal Schedule(string text)
    {
        Text = text;
    }

    /// <summary>The schedule as written.</summary>
    public string Text { get; }

    /// <summary>For a plain period, as in <c>Interval 5m</c>, how long between ticks; null for a calendar schedule.</summary>
    public TimeSpan? Period { get; internal init; }

    /// <summary>Whether it's a plain period rather than times on a calendar.</summary>
    public bool IsPeriod => Period is not null;

    /// <summary>What a calendar schedule's step counts in.</summary>
    public ScheduleUnit Unit { get; internal set; } = ScheduleUnit.Day;

    /// <summary>Every how many of <see cref="Unit"/> it ticks: 2 for "every other". 1 unless set.</summary>
    public int Every { get; internal set; } = 1;

    /// <summary>For "every 15m": the time between ticks within each day, or within <see cref="Window"/>.</summary>
    public TimeSpan? Step { get; internal set; }

    /// <summary>The times of day it ticks at, in order. Midnight unless set, or none with a <see cref="Step"/>.</summary>
    public IReadOnlyList<TimeOnly> Times { get; internal set; } = [];

    /// <summary>For "between 09:00 and 17:00": the part of each day a <see cref="Step"/> ticks in, both ends included.</summary>
    public (TimeOnly From, TimeOnly To)? Window { get; internal set; }

    /// <summary>The days of the week it ticks on, if it names any.</summary>
    public IReadOnlySet<DayOfWeek> Weekdays { get; internal set; } = new HashSet<DayOfWeek>();

    /// <summary>The days of the month it ticks on, if it names any: 1 to 31, or -1 for the last.</summary>
    public IReadOnlySet<int> MonthDays { get; internal set; } = new HashSet<int>();

    /// <summary>Days such as the first Monday of the month, if it names any.</summary>
    public IReadOnlySet<NthWeekday> NthWeekdays { get; internal set; } = new HashSet<NthWeekday>();

    /// <summary>The months it ticks in, 1 to 12, or empty for all.</summary>
    public IReadOnlySet<int> Months { get; internal set; } = new HashSet<int>();

    /// <summary>The first day it can tick, if given.</summary>
    public DateOnly? From { get; internal set; }

    /// <summary>The last day it can tick, if given.</summary>
    public DateOnly? Until { get; internal set; }

    /// <summary>Whether it names any days, of the week or of the month.</summary>
    public bool NamesDays => Weekdays.Count > 0 || MonthDays.Count > 0 || NthWeekdays.Count > 0;

    /// <summary>A plain period, as <c>Interval 5m</c> takes it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">It isn't longer than zero.</exception>
    public static Schedule OfPeriod(TimeSpan period) =>
        period > TimeSpan.Zero
            ? new Schedule(WriteDuration(period)) { Period = period }
            : throw new ArgumentOutOfRangeException(nameof(period), "The period must be longer than zero.");

    /// <summary>
    /// A duration written in a pipeline. One written as a clock, as in <c>07:00</c>, is refused, since it reads as a
    /// period of seven hours where a time of day was almost certainly meant (Q734).
    /// </summary>
    public static Schedule FromDuration(TimeSpan duration, string written)
    {
        ArgumentNullException.ThrowIfNull(written);
        if (written.Contains(':', StringComparison.Ordinal))
        {
            throw new FormatException(
                $"{written} here would mean every {WriteDuration(duration)}, not a time of day. For a time of day, put it in quotes, as in \"{written}\"; for a period, write {WriteDuration(duration)}.");
        }
        return OfPeriod(duration);
    }

    /// <summary>Reads a schedule, such as <c>07:00 on weekdays</c>, or a duration such as <c>5m</c>.</summary>
    /// <exception cref="TextFormatException">It can't be read; the message says why, and where.</exception>
    public static Schedule Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        return ScheduleReader.Read(s);
    }

    /// <inheritdoc/>
    public static bool TryParse(string? s, IFormatProvider? provider, out Schedule result)
    {
        result = null!;
        if (s is null)
            return false;
        try
        {
            result = ScheduleReader.Read(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The times it names in a time zone.</summary>
    /// <param name="zone">The zone its times of day and dates are in.</param>
    /// <param name="anchor">
    /// For "every other" and the like without <see cref="From"/>: the time it was first started, in UTC, so its first
    /// tick after that counts as the first (Q740). Ignored when <see cref="From"/> is given.
    /// </param>
    /// <param name="weekStart">The day weeks start on, for counting every n weeks: Monday unless given (Q789).</param>
    public Timetable In(TimeZoneInfo zone, DateTime? anchor = null, DayOfWeek weekStart = DayOfWeek.Monday) => new(this, zone, anchor, weekStart);

    /// <summary>
    /// Whether which days tick together depends on the day weeks start on: counted every two or more weeks, with
    /// days of the week named on both sides of some start, as "every other week on Sun and Mon" (Q789).
    /// </summary>
    public bool DependsOnWeekStart => Period is null && Unit == ScheduleUnit.Week && Every > 1 && Weekdays.Count > 1;

    /// <summary>
    /// A short form for a drawing, such as "07:00 Mon–Fri" or "every 2 weeks: Thu 10:00 from 1 Jan 2027", or the
    /// period for a plain one.
    /// </summary>
    public string Summary()
    {
        if (Period is { } period)
            return "every " + WriteDuration(period);
        var parts = new List<string>();
        if (Every > 1)
            parts.Add($"every {Every} {Unit.ToString().ToLowerInvariant()}s:");
        if (Step is { } step)
            parts.Add("every " + WriteDuration(step));
        if (Window is { } window)
            parts.Add($"{Clock(window.From)}–{Clock(window.To)}");
        if (Times.Count > 0)
            parts.Add(string.Join(", ", Times.Select(Clock)));
        if (DaysSummary() is { } days)
            parts.Add(days);
        if (Months.Count > 0)
            parts.Add(Ranges(Months.Order().ToList(), m => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m)));
        if (From is { } from)
            parts.Add("from " + Date(from));
        if (Until is { } until)
            parts.Add("until " + Date(until));
        return string.Join(" ", parts);
    }

    /// <inheritdoc/>
    public override string ToString() => Text;

    private string? DaysSummary()
    {
        var parts = new List<string>();
        if (Weekdays.Count > 0)
        {
            // Monday first, as the week counts.
            var ordered = Weekdays.Select(d => ((int)d + 6) % 7).Order().ToList();
            parts.Add(Ranges(ordered, i => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)((i + 1) % 7))));
        }
        foreach (var nth in NthWeekdays.OrderBy(n => n.Nth < 0 ? 9 : n.Nth).ThenBy(n => ((int)n.Day + 6) % 7))
            parts.Add($"{Ordinal(nth.Nth)} {CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(nth.Day)}");
        foreach (var day in MonthDays.OrderBy(d => d < 0 ? 99 : d))
            parts.Add(day < 0 ? "last day" : Ordinal(day));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    // Runs of three or more written as a range, as Mon–Fri.
    private static string Ranges(List<int> values, Func<int, string> name)
    {
        var parts = new List<string>();
        for (var i = 0; i < values.Count;)
        {
            var j = i;
            while (j + 1 < values.Count && values[j + 1] == values[j] + 1)
                j++;
            if (j - i >= 2)
                parts.Add($"{name(values[i])}–{name(values[j])}");
            else
                parts.AddRange(values[i..(j + 1)].Select(name));
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// A time zone's name as people know it, such as Europe/London, where the system gives an older one for the same
    /// zone, as macOS gives GB-Eire. Its own name where there's nothing better.
    /// </summary>
    public static string ZoneName(TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (zone.Id.Contains('/', StringComparison.Ordinal) || zone.Id == "UTC")
            return zone.Id;
        return TimeZoneInfo.TryConvertIanaIdToWindowsId(zone.Id, out var windows)
            && TimeZoneInfo.TryConvertWindowsIdToIanaId(windows, out var iana) ? iana : zone.Id;
    }

    internal static string Ordinal(int n) => n switch
    {
        < 0 => "last",
        _ when n % 100 is 11 or 12 or 13 => n + "th",
        _ when n % 10 == 1 => n + "st",
        _ when n % 10 == 2 => n + "nd",
        _ when n % 10 == 3 => n + "rd",
        _ => n + "th",
    };

    internal static string Clock(TimeOnly time) =>
        time.ToString(time.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);

    internal static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>A duration as Meeplang writes it, such as 15m or 1h30m.</summary>
    internal static string WriteDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return "0s";
        var text = new StringBuilder();
        void Part(long amount, string unit)
        {
            if (amount > 0)
                text.Append(amount.ToString(CultureInfo.InvariantCulture)).Append(unit);
        }
        Part((long)duration.TotalDays, "d");
        Part(duration.Hours, "h");
        Part(duration.Minutes, "m");
        Part(duration.Seconds, "s");
        Part(duration.Milliseconds, "ms");
        return text.Length == 0 ? duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) + "ms" : text.ToString();
    }
}

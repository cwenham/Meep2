using System.Globalization;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Scheduling;

/// <summary>
/// Reads a schedule's phrase (interval-calendar.md, "The grammar"): a duration such as <c>5m</c>, or clauses starting
/// <c>every</c>, <c>at</c>, <c>on</c>, <c>in</c>, <c>between</c>, <c>from</c> and <c>until</c>. A time or a day
/// written first needs no <c>at</c> or <c>on</c>, as in <c>07:00 on weekdays</c>.
/// </summary>
internal sealed class ScheduleReader
{
    private readonly string _text;
    private readonly List<Token> _tokens;
    private readonly Schedule _schedule;
    private readonly Dictionary<string, Token> _clauses = [];
    private readonly List<TimeOnly> _times = [];
    private readonly HashSet<DayOfWeek> _weekdays = [];
    private readonly HashSet<int> _monthDays = [];
    private readonly HashSet<NthWeekday> _nth = [];
    private readonly HashSet<int> _months = [];
    private int _at;

    private ScheduleReader(string text)
    {
        _text = text;
        _tokens = Lex(text);
        _schedule = new Schedule(text.Trim());
    }

    public static Schedule Read(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new TextFormatException("The schedule is empty. Write a period, as in 5m, or when, as in \"07:00 on weekdays\".", 0, 0);
        var reader = new ScheduleReader(text);
        if (reader._tokens is [{ Kind: Kind.Duration } only, { Kind: Kind.End }])
        {
            // A duration alone, quoted or not, is a plain period, ticking from the start (Q736).
            return Schedule.FromDuration(only.Duration, only.Text);
        }
        return reader.ReadPhrase();
    }

    private Schedule ReadPhrase()
    {
        while (Peek.Kind != Kind.End)
        {
            var token = Peek;
            if (token.Kind == Kind.Comma || token.Is("and"))
            {
                _at++;
                continue;
            }
            if (token.Is("every"))
                Clause("every", Every);
            else if (token.Is("daily"))
                Clause("every", () => _at++);
            else if (token.Is("at"))
                Clause("at", () => { _at++; Times(); });
            else if (IsTimeStart(_at))
                Clause("at", Times);
            else if (token.Is("on"))
                Clause("on", () => { _at++; Days(); });
            else if (IsDayStart(_at))
                Clause("on", Days);
            else if (token.Is("in"))
                Clause("in", () => { _at++; Months(); });
            else if (token.Is("between"))
                Clause("between", Window);
            else if (token.Is("from") || token.Is("beginning") || token.Is("starting"))
                Clause("from", () => { _at++; SkipWord("on"); _schedule.From = Date(); });
            else if (token.Is("until") || token.Is("till") || token.Is("ending"))
                Clause("until", () => { _at++; SkipWord("on"); _schedule.Until = Date(); });
            else
                throw Error(token, $"{Show(token)} isn't part of a schedule here. Expected every, at, on, in, between, from or until, as in \"every day at 07:00\"." + DidYouMean(token, ClauseWords));
        }
        _schedule.Times = [.. _times.Distinct().Order()];
        _schedule.Weekdays = _weekdays;
        _schedule.MonthDays = _monthDays;
        _schedule.NthWeekdays = _nth;
        _schedule.Months = _months;
        Check();
        return _schedule;
    }

    // Each clause once: "at 07:00 and 19:00", not "at 07:00 at 19:00".
    private void Clause(string name, Action read)
    {
        var token = Peek;
        if (_clauses.TryGetValue(name, out var first))
        {
            throw Error(token, name switch
            {
                "at" => $"The schedule already gave its times at {Show(first)}. Give them all together, as in at 07:00 and 19:00.",
                "on" => $"The schedule already gave its days at {Show(first)}. Give them all together, as in on Mon, Wed and Fri.",
                _ => $"The schedule already says {name}. Say it once.",
            });
        }
        _clauses[name] = token;
        read();
    }

    // every day | every other Thursday | every 2 weeks | every 3rd month | every weekday | every 15m | every 2 hours
    private void Every()
    {
        var every = Take();
        int? n = null;
        var token = Peek;
        if (token.Is("other"))
        {
            n = 2;
            _at++;
        }
        else if (token.Kind is Kind.Ordinal or Kind.Number)
        {
            n = (int)Math.Min(token.Number, 1000);
            _at++;
        }
        else if (token.Kind == Kind.Word && OrdinalWords.TryGetValue(token.Text, out var word) && word > 1)
        {
            n = word;
            _at++;
        }
        else if (token.Kind == Kind.Duration)
        {
            _at++;
            _schedule.Step = token.Duration;
            return;
        }
        if (n is 0)
            throw Error(token, "every 0 never ticks. Start from 1, as in every 2 days.");

        var unit = Peek;
        if (unit.Kind != Kind.Word)
            throw Error(unit, $"Expected what {Show(every)} counts after it, such as day, week, month, Thursday, weekday or 15m.");
        if (TimeUnits.TryGetValue(unit.Text, out var length))
        {
            _at++;
            _schedule.Step = length * (n ?? 1);
            return;
        }
        _schedule.Every = n ?? 1;
        switch (unit.Text)
        {
            case "day" or "days":
                _schedule.Unit = ScheduleUnit.Day;
                _at++;
                return;
            case "week" or "weeks":
                _schedule.Unit = ScheduleUnit.Week;
                _at++;
                return;
            case "month" or "months":
                _schedule.Unit = ScheduleUnit.Month;
                _at++;
                return;
            case "year" or "years":
                _schedule.Unit = ScheduleUnit.Year;
                _at++;
                return;
        }
        if (IsWeekdayWord(unit.Text))
        {
            // "every Thursday" and "every weekday" name days of the week, counted in weeks.
            _schedule.Unit = n > 1 ? ScheduleUnit.Week : ScheduleUnit.Day;
            _clauses["on"] = unit;
            Days();
            return;
        }
        throw Error(unit, $"{Show(unit)} isn't something every can count. Expected day, week, month, year, a day such as Thursday, weekday, or a period such as 15m.");
    }

    // 07:00 | 7am | 10:30pm | noon | midnight, in a list joined by commas and "and".
    private void Times()
    {
        if (Peek.Kind == Kind.Number)
            throw Error(Peek, $"{Show(Peek)} needs am or pm, or minutes, as in {Peek.Text}am or {Peek.Text}:00.");
        if (!IsTimeStart(_at))
            throw Error(Peek, "Expected a time of day, such as 07:00, 7am or noon." + DidYouMean(Peek, "noon", "midnight"));
        do
            _times.Add(Time());
        while (Separated(IsTimeStart));
    }

    private TimeOnly Time()
    {
        var token = Take();
        if (token.Is("noon"))
            return new TimeOnly(12, 0);
        if (token.Is("midnight"))
            return new TimeOnly(0, 0);
        int hour, minute = 0, second = 0, meridiem;
        if (token.Kind == Kind.Time)
        {
            (hour, minute, second, meridiem) = (token.Time.Hour, token.Time.Minute, token.Time.Second, token.Meridiem);
        }
        else if (token.Kind == Kind.Number)
        {
            (hour, meridiem) = ((int)Math.Min(token.Number, 100), 0);
        }
        else
        {
            throw Error(token, "Expected a time of day, such as 07:00, 7am or noon.");
        }
        if (meridiem == 0 && (Peek.Is("am") || Peek.Is("pm")))
            meridiem = Take().Is("am") ? 1 : 2;
        if (meridiem != 0)
        {
            if (hour is < 1 or > 12)
                throw Error(token, $"{Show(token)} isn't a time: with am or pm, the hour is 1 to 12.");
            hour = hour % 12 + (meridiem == 2 ? 12 : 0);
        }
        else if (token.Kind == Kind.Number)
        {
            throw Error(token, $"{Show(token)} needs am or pm, or minutes, as in {token.Text}am or {token.Text}:00.");
        }
        if (hour > 23 || minute > 59 || second > 59)
            throw Error(token, $"{Show(token)} isn't a time of day: write it from 00:00 to 23:59.");
        return new TimeOnly(hour, minute, second);
    }

    // weekdays | weekends | Mon, Wed and Fri | the 1st and 15th | the last day | the first Monday
    private void Days()
    {
        if (!IsDayStart(_at))
            throw Error(Peek, "Expected a day, such as weekdays, Monday, the 1st, the last day or the first Monday." + DidYouMean(Peek, DayWords));
        do
        {
            Day();
            OfTheMonth();
        }
        while (Separated(IsDayStart));
    }

    // "of the month", "of each month" or "of every month" after a day of the month says nothing more.
    private void OfTheMonth()
    {
        if (!Peek.Is("of"))
            return;
        var start = _at;
        _at++;
        if (Peek.Is("the") || Peek.Is("each") || Peek.Is("every"))
            _at++;
        if (Peek.Is("month"))
        {
            _at++;
            return;
        }
        _at = start;
    }

    private void Day()
    {
        SkipWord("the");
        var token = Peek;
        if (token.Kind == Kind.Word && WeekdaySets.TryGetValue(token.Text, out var set))
        {
            _at++;
            _weekdays.UnionWith(set);
            return;
        }
        if (token.Kind == Kind.Word && Weekday(token.Text) is { } day)
        {
            _at++;
            _weekdays.Add(day);
            return;
        }

        // Ordinals, then what they count: "the 1st and 15th", "the first and third Monday", "the last day".
        var ordinals = new List<(int N, Token Token)> { Ordinal() };
        while (Separated(IsOrdinal))
            ordinals.Add(Ordinal());
        var after = Peek;
        if (after.Kind == Kind.Word && Weekday(after.Text) is { } counted)
        {
            _at++;
            foreach (var (n, at) in ordinals)
            {
                if (n is < -1 or 0 or > 5)
                    throw Error(at, $"There's no {Show(at)} {Show(after)} in a month. Use first to fifth, or last.");
                _nth.Add(new NthWeekday(n, counted));
            }
            return;
        }
        if (after.Is("day") || after.Is("days"))
            _at++;
        foreach (var (n, at) in ordinals)
        {
            if (n is < -1 or 0 or > 31)
                throw Error(at, $"There's no {Show(at)} day in a month. Use 1st to 31st, or last.");
            _monthDays.Add(n);
        }
    }

    private (int, Token) Ordinal()
    {
        SkipWord("the");
        var token = Take();
        if (token.Kind == Kind.Ordinal)
            return ((int)Math.Min(token.Number, 1000), token);
        if (token.Kind == Kind.Word && OrdinalWords.TryGetValue(token.Text, out var n))
            return (n, token);
        throw Error(token, "Expected a day, such as weekdays, Monday, the 1st, the last day or the first Monday.");
    }

    // December | Jun, Jul and Aug
    private void Months()
    {
        do
        {
            var token = Take();
            if (token.Kind != Kind.Word || Month(token.Text) is not { } month)
                throw Error(token, "Expected a month, such as December or Jun." + DidYouMean(token, CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Where(m => m.Length > 0)));
            _months.Add(month);
        }
        while (Separated(i => Tok(i).Kind == Kind.Word && Month(Tok(i).Text) is not null));
    }

    // between 09:00 and 17:00
    private void Window()
    {
        _at++;
        var from = Time();
        if (!Peek.Is("and"))
            throw Error(Peek, "Expected and after the window's start, as in between 09:00 and 17:00.");
        _at++;
        var to = Time();
        _schedule.Window = (from, to);
    }

    // 2027-01-01 | Jan 1st, 2027 | January 1 2027 | 1 January 2027 | 1st of Jan 2027
    private DateOnly Date()
    {
        var token = Peek;
        if (token.Kind == Kind.Date)
        {
            _at++;
            return token.Date;
        }
        int day, month;
        var start = token;
        if (token.Kind == Kind.Word && Month(token.Text) is { } named)
        {
            _at++;
            month = named;
            day = DayNumber();
        }
        else if (token.Kind is Kind.Ordinal or Kind.Number)
        {
            day = DayNumber();
            SkipWord("of");
            var name = Take();
            if (name.Kind != Kind.Word || Month(name.Text) is not { } after)
                throw Error(name, "Expected a month after the day, as in 1 January 2027.");
            month = after;
        }
        else
        {
            throw Error(token, "Expected a date, such as 2027-01-01 or Jan 1st, 2027.");
        }
        if (Peek.Kind == Kind.Comma && Tok(_at + 1).Kind == Kind.Number)
            _at++;
        var year = Peek;
        if (year.Kind != Kind.Number || year.Text.Length != 4)
            throw Error(year, "A date needs its year, as in Jan 1st, 2027.");
        _at++;
        if (day > DateTime.DaysInMonth((int)year.Number, month))
            throw Error(start, $"There's no day {day} in {CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month)} {year.Number}.");
        return new DateOnly((int)year.Number, month, day);
    }

    private int DayNumber()
    {
        var token = Take();
        if (token.Kind is not (Kind.Ordinal or Kind.Number) || token.Number is < 1 or > 31)
            throw Error(token, "Expected the day of the month, such as 1st or 15.");
        return (int)token.Number;
    }

    // What the clauses mean together, once they're all read.
    private void Check()
    {
        var s = _schedule;
        if (s.Step is { } step)
        {
            if (_times.Count > 0)
                throw new TextFormatException($"A schedule that ticks every {Schedule.WriteDuration(step)} can't also give times with at. To tick only in part of the day, write between, as in every {Schedule.WriteDuration(step)} between 09:00 and 17:00.");
            if (step < TimeSpan.FromSeconds(1))
                throw new TextFormatException($"every {Schedule.WriteDuration(step)} is too often for a schedule. For less than a second, write the period alone, without quotes, as in Interval {Schedule.WriteDuration(step)}.");
            if (step >= TimeSpan.FromDays(1))
            {
                if (step.Ticks % TimeSpan.TicksPerDay != 0 || s.Window is not null)
                    throw new TextFormatException($"every {Schedule.WriteDuration(step)} is longer than a day. Write whole days, as in every 2 days at 07:00, or the period alone, without quotes, as in Interval {Schedule.WriteDuration(step)}.");
                s.Step = null;
                s.Unit = ScheduleUnit.Day;
                s.Every = (int)(step.Ticks / TimeSpan.TicksPerDay);
            }
        }
        if (s.Window is { } window)
        {
            if (s.Step is null)
                throw new TextFormatException("between … and … needs a step to tick at, as in every 15m between 09:00 and 17:00.");
            if (window.To == window.From)
                throw new TextFormatException($"between {Schedule.Clock(window.From)} and {Schedule.Clock(window.To)} starts and ends at the same time, so it's no time at all.");
            if (window.To < window.From)
                throw new TextFormatException(AcrossMidnight(window.From, window.To, s.Step.Value));
        }
        if (s.Step is null && _times.Count == 0)
            s.Times = [TimeOnly.MinValue];
        if (s.From is { } from && s.Until is { } until && until < from)
            throw new TextFormatException($"It ends on {Schedule.Date(until)}, before it starts on {Schedule.Date(from)}.");
        var start = s.From ?? new DateOnly(2001, 1, 1);
        if (s.In(TimeZoneInfo.Utc, start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).Next(start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddTicks(-1)) is null)
            throw new TextFormatException($"\"{s.Text}\" never ticks: no day fits all it asks for.");
    }

    // A window can't cross midnight (Q788): two Intervals say which days the hours after midnight belong to.
    private static string AcrossMidnight(TimeOnly from, TimeOnly to, TimeSpan step)
    {
        var start = from.ToTimeSpan();
        var steps = (TimeSpan.FromDays(1) - TimeSpan.FromTicks(1) - start).Ticks / step.Ticks;
        var last = TimeOnly.FromTimeSpan(start + step * steps);
        var every = Schedule.WriteDuration(step);
        return $"between {Schedule.Clock(from)} and {Schedule.Clock(to)} ends before it starts. A window can't cross midnight: " +
            $"write it as two Intervals, \"every {every} between {Schedule.Clock(from)} and {Schedule.Clock(last)}\" and " +
            $"\"every {every} between 00:00 and {Schedule.Clock(to)}\", each with the days it's for.";
    }

    // A comma or "and", then something that passes the test, as in a list "Mon, Wed and Fri".
    private bool Separated(Func<int, bool> next)
    {
        if (Peek.Kind == Kind.Comma || Peek.Is("and"))
        {
            if (next(_at + 1))
            {
                _at++;
                return true;
            }
            if (Peek.Kind == Kind.Comma && Tok(_at + 1).Is("and") && next(_at + 2))
            {
                _at += 2;
                return true;
            }
        }
        return false;
    }

    private bool IsTimeStart(int i)
    {
        var token = Tok(i);
        return token.Kind == Kind.Time || token.Is("noon") || token.Is("midnight")
            || (token.Kind == Kind.Number && (Tok(i + 1).Is("am") || Tok(i + 1).Is("pm")));
    }

    private bool IsDayStart(int i)
    {
        var token = Tok(i);
        if (token.Is("the"))
            token = Tok(i + 1);
        return token.Kind == Kind.Ordinal
            || (token.Kind == Kind.Word && (WeekdaySets.ContainsKey(token.Text) || Weekday(token.Text) is not null || OrdinalWords.ContainsKey(token.Text)));
    }

    private bool IsOrdinal(int i)
    {
        var token = Tok(i);
        if (token.Is("the"))
            token = Tok(i + 1);
        return token.Kind == Kind.Ordinal || (token.Kind == Kind.Word && OrdinalWords.ContainsKey(token.Text));
    }

    private static bool IsWeekdayWord(string word) => WeekdaySets.ContainsKey(word) || Weekday(word) is not null;

    // " Did you mean Wednesday?" for a word a letter or two away from one the grammar knows.
    private static string DidYouMean(Token token, params IEnumerable<string> words)
    {
        if (token.Kind != Kind.Word || token.Text.Length < 3)
            return "";
        var best = words.Select(w => (Word: w, Distance: Distance(token.Text, w))).Where(c => c.Distance <= 2).MinBy(c => c.Distance);
        return best.Word is null ? "" : $" Did you mean {best.Word}?";
    }

    private static IEnumerable<string> DayWords =>
        ["weekdays", "weekends", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "first", "second", "third", "fourth", "fifth", "last"];

    private static IEnumerable<string> ClauseWords => ["every", "at", "on", "in", "between", "from", "until", "daily", "noon", "midnight", .. DayWords];

    private static int Distance(string a, string b)
    {
        b = b.ToLowerInvariant();
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    private void SkipWord(string word)
    {
        if (Peek.Is(word))
            _at++;
    }

    private Token Peek => Tok(_at);

    private Token Tok(int i) => i < _tokens.Count ? _tokens[i] : _tokens[^1];

    private Token Take() => _tokens[Math.Min(_at++, _tokens.Count - 1)];

    private string Show(Token token) => token.Kind == Kind.End ? "the end" : _text.Substring(token.Start, token.Length);

    private static TextFormatException Error(Token token, string message) =>
        new(message, token.Start, token.Kind == Kind.End ? 0 : token.Length);

    // The words of the grammar.

    private static readonly Dictionary<string, int> OrdinalWords = new()
    {
        ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["fifth"] = 5, ["last"] = -1,
    };

    private static readonly Dictionary<string, TimeSpan> TimeUnits = new()
    {
        ["second"] = TimeSpan.FromSeconds(1), ["seconds"] = TimeSpan.FromSeconds(1), ["sec"] = TimeSpan.FromSeconds(1), ["secs"] = TimeSpan.FromSeconds(1),
        ["minute"] = TimeSpan.FromMinutes(1), ["minutes"] = TimeSpan.FromMinutes(1), ["min"] = TimeSpan.FromMinutes(1), ["mins"] = TimeSpan.FromMinutes(1),
        ["hour"] = TimeSpan.FromHours(1), ["hours"] = TimeSpan.FromHours(1),
    };

    private static readonly Dictionary<string, DayOfWeek[]> WeekdaySets = new()
    {
        ["weekday"] = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
        ["weekdays"] = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
        ["weekend"] = [DayOfWeek.Saturday, DayOfWeek.Sunday],
        ["weekends"] = [DayOfWeek.Saturday, DayOfWeek.Sunday],
    };

    private static readonly Dictionary<string, DayOfWeek> Weekdays = new()
    {
        ["mon"] = DayOfWeek.Monday, ["monday"] = DayOfWeek.Monday,
        ["tue"] = DayOfWeek.Tuesday, ["tues"] = DayOfWeek.Tuesday, ["tuesday"] = DayOfWeek.Tuesday,
        ["wed"] = DayOfWeek.Wednesday, ["weds"] = DayOfWeek.Wednesday, ["wednesday"] = DayOfWeek.Wednesday,
        ["thu"] = DayOfWeek.Thursday, ["thur"] = DayOfWeek.Thursday, ["thurs"] = DayOfWeek.Thursday, ["thursday"] = DayOfWeek.Thursday,
        ["fri"] = DayOfWeek.Friday, ["friday"] = DayOfWeek.Friday,
        ["sat"] = DayOfWeek.Saturday, ["saturday"] = DayOfWeek.Saturday,
        ["sun"] = DayOfWeek.Sunday, ["sunday"] = DayOfWeek.Sunday,
    };

    // Monday, Mondays or Mon.
    private static DayOfWeek? Weekday(string word) =>
        Weekdays.TryGetValue(word, out var day) || (word.Length > 4 && word.EndsWith('s') && Weekdays.TryGetValue(word[..^1], out day)) ? day : null;

    private static int? Month(string word)
    {
        if (word == "sept")
            return 9;
        for (var m = 1; m <= 12; m++)
        {
            var name = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(m).ToLowerInvariant();
            if (word == name || word == name[..3])
                return m;
        }
        return null;
    }

    // Lexing: words, numbers, ordinals (1st), times (07:00, 7am), durations (15m, 1h30m), ISO dates and commas.

    private enum Kind
    {
        Word,
        Number,
        Ordinal,
        Time,
        Duration,
        Date,
        Comma,
        End,
    }

    private readonly record struct Token(Kind Kind, int Start, int Length, string Text)
    {
        public long Number { get; init; }

        public TimeOnly Time { get; init; }

        // 0 for none, 1 for am, 2 for pm, when written straight after the time.
        public int Meridiem { get; init; }

        public TimeSpan Duration { get; init; }

        public DateOnly Date { get; init; }

        public bool Is(string word) => Kind == Kind.Word && Text == word;
    }

    private static List<Token> Lex(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == ',')
            {
                tokens.Add(new Token(Kind.Comma, i, 1, ","));
                i++;
            }
            else if (char.IsLetter(c))
            {
                var start = i;
                while (i < text.Length && (char.IsLetter(text[i]) || text[i] == '\''))
                    i++;
                tokens.Add(new Token(Kind.Word, start, i - start, text[start..i].ToLowerInvariant()));
            }
            else if (char.IsAsciiDigit(c))
            {
                tokens.Add(Numeric(text, ref i));
            }
            else
            {
                var what = c is '-' or '–' or '—' ? $"{c} isn't part of a schedule: for a window, write between 09:00 and 17:00." : $"{c} isn't part of a schedule.";
                throw new TextFormatException(what, i, 1);
            }
        }
        tokens.Add(new Token(Kind.End, text.Length, 0, ""));
        return tokens;
    }

    private static Token Numeric(string text, ref int i)
    {
        var start = i;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
            i++;
        var digits = text[start..i];
        var number = digits.Length > 9 ? long.MaxValue : long.Parse(digits, CultureInfo.InvariantCulture);

        // 07:00, 7:30:15, 10:30pm
        if (i + 1 < text.Length && text[i] == ':' && char.IsAsciiDigit(text[i + 1]))
        {
            var parts = new List<long> { number };
            while (i + 1 < text.Length && text[i] == ':' && char.IsAsciiDigit(text[i + 1]))
            {
                i++;
                var from = i;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
                if (i - from != 2)
                    throw new TextFormatException($"{text[start..i]} isn't a time: write minutes and seconds with two digits, as in 07:05.", start, i - start);
                parts.Add(long.Parse(text[from..i], CultureInfo.InvariantCulture));
            }
            if (parts.Count > 3 || parts[0] > 99)
                throw new TextFormatException($"{text[start..i]} isn't a time of day, such as 07:00.", start, i - start);
            var meridiem = Suffix(text, ref i) switch
            {
                null => 0,
                "am" => 1,
                "pm" => 2,
                _ => throw new TextFormatException($"{text[start..i]} isn't a time: after a time, only am or pm.", start, i - start),
            };
            var (h, m, s) = ((int)parts[0], (int)parts[1], parts.Count > 2 ? (int)parts[2] : 0);
            if (m > 59 || s > 59 || (meridiem == 0 && h > 23))
                throw new TextFormatException($"{text[start..i]} isn't a time of day: write it from 00:00 to 23:59.", start, i - start);
            return new Token(Kind.Time, start, i - start, text[start..i]) { Time = new TimeOnly(Math.Min(h, 23), m, s), Meridiem = meridiem };
        }

        // 2027-01-01
        if (digits.Length == 4 && i + 5 < text.Length && text[i] == '-')
        {
            var end = i;
            while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '-'))
                end++;
            var written = text[start..end];
            i = end;
            if (!DateOnly.TryParseExact(written, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new TextFormatException($"{written} isn't a date. Write it as 2027-01-01, year first.", start, end - start);
            return new Token(Kind.Date, start, end - start, written) { Date = date };
        }

        // 01/02/2027 and 1.2.2027 mean different days in different countries.
        if (i + 1 < text.Length && text[i] is '/' or '.' && char.IsAsciiDigit(text[i + 1]))
        {
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] is '/' or '.'))
                i++;
            throw new TextFormatException($"{text[start..i]} could mean different days in different countries. Write it as 2027-01-01, or as Jan 1st, 2027.", start, i - start);
        }

        if (i < text.Length && char.IsAsciiLetter(text[i]))
        {
            var letters = i;
            var suffix = Suffix(text, ref i)!;
            if (suffix is "st" or "nd" or "rd" or "th")
                return new Token(Kind.Ordinal, start, i - start, text[start..i]) { Number = number };
            if (suffix is "am" or "pm")
            {
                if (number is < 1 or > 12)
                    throw new TextFormatException($"{text[start..i]} isn't a time: with am or pm, the hour is 1 to 12.", start, i - start);
                return new Token(Kind.Time, start, i - start, text[start..i]) { Time = new TimeOnly((int)number, 0), Meridiem = suffix == "am" ? 1 : 2 };
            }

            // 15m, 1h30m, 90s: a duration, as Meeplang writes them.
            i = letters;
            var total = TimeSpan.Zero;
            var amount = number;
            while (true)
            {
                var unit = Suffix(text, ref i);
                TimeSpan size = unit switch
                {
                    "ms" => TimeSpan.FromMilliseconds(1),
                    "s" => TimeSpan.FromSeconds(1),
                    "m" => TimeSpan.FromMinutes(1),
                    "h" => TimeSpan.FromHours(1),
                    "d" => TimeSpan.FromDays(1),
                    _ => throw new TextFormatException($"{text[start..i]} isn't part of a schedule. A period is written as 15m, 2h or 1h30m.", start, i - start),
                };
                if (amount > 100_000_000)
                    throw new TextFormatException($"{text[start..i]} is too long a period.", start, i - start);
                total += size * amount;
                if (i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    var from = i;
                    while (i < text.Length && char.IsAsciiDigit(text[i]))
                        i++;
                    if (i >= text.Length || !char.IsAsciiLetter(text[i]))
                        throw new TextFormatException($"{text[start..i]}: a number after a period needs a unit too, as in 1h30m.", start, i - start);
                    amount = long.Parse(text[from..i], CultureInfo.InvariantCulture);
                    continue;
                }
                break;
            }
            return new Token(Kind.Duration, start, i - start, text[start..i]) { Duration = total };
        }
        return new Token(Kind.Number, start, i - start, digits) { Number = number };
    }

    // The letters straight after a number, lowercased, or null if there are none.
    private static string? Suffix(string text, ref int i)
    {
        var start = i;
        while (i < text.Length && char.IsAsciiLetter(text[i]))
            i++;
        return i == start ? null : text[start..i].ToLowerInvariant();
    }
}

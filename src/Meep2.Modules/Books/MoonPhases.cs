using System.Globalization;
using Meep2.SDK.Library;

namespace Meep2.Modules.Books;

/// <summary>
/// The Moon's principal phases, new, first quarter, full and last quarter, without end either way
/// (library-expansion.md, Q754). Item 0 is the new moon of 6 January 2000, so item 2 is the full moon after it and
/// item -1 the last quarter before it. Looked up by a time, as <c>library["Moon Phases"][msg.Created]</c>, it gives the
/// Moon at that moment.
/// </summary>
/// <remarks>
/// <para>
/// Worked out from the Moon's and the Sun's longitudes, after Jean Meeus's <i>Astronomical Algorithms</i> (chapters 25
/// and 47), with the time of each phase found by Newton's method from its mean time (chapter 49). The times are good
/// to a minute or two between 1900 and 2100, and drift slowly outside them, as ΔT (the difference between the Earth's
/// clock and the ephemeris's) can only be estimated.
/// </para>
/// <para>
/// Enumerate keeping its own count starts at the first phase after the pipeline starts, not in 2000, so a pipeline
/// shows the coming phases (as the user's notes on short-lived processes ask: start where the person is looking).
/// </para>
/// </remarks>
public sealed class MoonPhaseBook : Book<MoonPhase>, ISequence
{
    /// <summary>The mean length of a lunation, in days.</summary>
    public const double SynodicMonth = 29.530588861;

    private const double J2000 = 2451545.0;
    private const double UnixEpoch = 2440587.5;
    private static readonly string[] s_principal = ["New Moon", "First Quarter", "Full Moon", "Last Quarter"];
    private static readonly string[] s_eight = ["New Moon", "Waxing Crescent", "First Quarter", "Waxing Gibbous", "Full Moon", "Waning Gibbous", "Last Quarter", "Waning Crescent"];

    /// <summary>The book.</summary>
    public static MoonPhaseBook Instance { get; } = new();

    private MoonPhaseBook()
        : base("Moon Phases")
    {
    }

    /// <inheritdoc/>
    public override long? Count => null;

    /// <inheritdoc/>
    public override long Place(long index) => index;

    /// <inheritdoc/>
    public override BookItem ItemAt(long place)
    {
        var lunation = Math.Floor(place / 4.0);
        var quarter = (int)(place - (lunation * 4));
        var time = PhaseTime(lunation, quarter);
        var moon = At(time);
        return moon with { Index = place, Text = s_principal[quarter], Time = time };
    }

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place)
    {
        for (var i = place; ; i++)
            yield return ItemAt(i);
    }

    /// <summary>The Moon at <paramref name="time"/>: its phase of eight, how lit it is and its age.</summary>
    public MoonPhase this[DateTime time] => At(time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc));

    /// <inheritdoc/>
    public long PlaceFrom(object bound) => FirstAfter(Bounds.Time(bound, Name), inclusive: true);

    /// <inheritdoc/>
    public long StartPlace(DateTime now) => FirstAfter(now, inclusive: false);

    /// <summary>The Moon's elongation from the Sun at a time, in degrees from 0 to 360.</summary>
    public static double Elongation(DateTime time)
    {
        var t = Centuries(time);
        return Normal(MoonLongitude(t) - SunLongitude(t));
    }

    private MoonPhase At(DateTime time)
    {
        var elongation = Elongation(time);
        var phase = s_eight[(int)Math.Floor(Normal(elongation + 22.5) / 45) % 8];
        var lastNew = LastNewMoon(time);
        var place = LastPrincipal(time);
        return new MoonPhase
        {
            Book = Name,
            Index = place,
            Text = phase,
            Time = time,
            Elongation = elongation,
            Illumination = (1 - Math.Cos(elongation * Math.PI / 180)) / 2,
            Age = (time - lastNew).TotalDays,
        };
    }

    // The place of the last principal phase at or before a time.
    private static long LastPrincipal(DateTime time)
    {
        var place = FirstAfter(time, inclusive: false) - 1;
        return place;
    }

    // The place of the first principal phase after (or at, if inclusive) a time.
    private static long FirstAfter(DateTime time, bool inclusive)
    {
        var guess = (long)Math.Floor((time - new DateTime(2000, 1, 6, 18, 14, 0, DateTimeKind.Utc)).TotalDays / SynodicMonth * 4) - 1;
        while (Before(guess, time, inclusive))
            guess++;
        while (!Before(guess - 1, time, inclusive))
            guess--;
        return guess;

        static bool Before(long place, DateTime time, bool inclusive)
        {
            var lunation = Math.Floor(place / 4.0);
            var at = PhaseTime(lunation, (int)(place - (lunation * 4)));
            return inclusive ? at < time : at <= time;
        }
    }

    private static DateTime LastNewMoon(DateTime time)
    {
        var lunation = Math.Floor((time - new DateTime(2000, 1, 6, 18, 14, 0, DateTimeKind.Utc)).TotalDays / SynodicMonth) + 1;
        var at = PhaseTime(lunation, 0);
        while (at > time)
            at = PhaseTime(--lunation, 0);
        return at;
    }

    // The time of a principal phase: the quarter (0 new to 3 last) of the lunation counted from January 2000's new moon.
    private static DateTime PhaseTime(double lunation, int quarter)
    {
        var k = lunation + (quarter / 4.0);
        var tt = 2451550.09766 + (SynodicMonth * k); // Meeus 49.1, mean phase, in Julian ephemeris days
        var target = quarter * 90.0;
        for (var i = 0; i < 8; i++)
        {
            var t = (tt - J2000) / 36525;
            var off = Normal(MoonLongitude(t) - SunLongitude(t) - target + 180) - 180;
            var step = off / 12.190749; // the Moon gains on the Sun about 12.19° a day
            tt -= step;
            if (Math.Abs(step) < 1e-7)
                break;
        }
        var utc = tt - (DeltaT(tt) / 86400);
        return new DateTime((long)Math.Round((utc - UnixEpoch) * TimeSpan.TicksPerDay) + DateTime.UnixEpoch.Ticks, DateTimeKind.Utc);
    }

    // Julian centuries of ephemeris time since J2000 at a UTC time.
    private static double Centuries(DateTime time)
    {
        var jd = UnixEpoch + ((time.ToUniversalTime() - DateTime.UnixEpoch).Ticks / (double)TimeSpan.TicksPerDay);
        var tt = jd + (DeltaT(jd) / 86400);
        return (tt - J2000) / 36525;
    }

    // The Sun's apparent longitude, in degrees (Meeus chapter 25, low accuracy, about 0.01°).
    private static double SunLongitude(double t)
    {
        var l0 = 280.46646 + (36000.76983 * t) + (0.0003032 * t * t);
        var m = Radians(357.52911 + (35999.05029 * t) - (0.0001537 * t * t));
        var c = ((1.914602 - (0.004817 * t) - (0.000014 * t * t)) * Math.Sin(m))
            + ((0.019993 - (0.000101 * t)) * Math.Sin(2 * m))
            + (0.000289 * Math.Sin(3 * m));
        var omega = Radians(125.04 - (1934.136 * t));
        return l0 + c - 0.00569 - (0.00478 * Math.Sin(omega));
    }

    // The Moon's longitude, in degrees (Meeus chapter 47, the larger terms of table 47.A, about 0.003°).
    private static double MoonLongitude(double t)
    {
        var l = 218.3164477 + (481267.88123421 * t) - (0.0015786 * t * t) + (t * t * t / 538841);
        var d = Radians(297.8501921 + (445267.1114034 * t) - (0.0018819 * t * t) + (t * t * t / 545868));
        var m = Radians(357.5291092 + (35999.0502909 * t) - (0.0001536 * t * t));
        var mm = Radians(134.9633964 + (477198.8675055 * t) + (0.0087414 * t * t) + (t * t * t / 69699));
        var f = Radians(93.2720950 + (483202.0175233 * t) - (0.0036539 * t * t));
        var a1 = Radians(119.75 + (131.849 * t));
        var a2 = Radians(53.09 + (479264.290 * t));
        var e = 1 - (0.002516 * t) - (0.0000074 * t * t);
        double sum = 0;
        foreach (var (cd, cm, cmm, cf, coefficient) in s_terms)
        {
            var factor = cm == 0 ? 1 : Math.Abs(cm) == 1 ? e : e * e;
            sum += coefficient * factor * Math.Sin((cd * d) + (cm * m) + (cmm * mm) + (cf * f));
        }
        sum += (3958 * Math.Sin(a1)) + (1962 * Math.Sin(Radians(l) - f)) + (318 * Math.Sin(a2));
        return l + (sum / 1_000_000);
    }

    // ΔT in seconds at a Julian day, from Espenak and Meeus's polynomials.
    private static double DeltaT(double jd)
    {
        var y = 2000 + ((jd - J2000) / 365.25);
        double u;
        if (y < 1900 || y >= 2150)
        {
            u = (y - 1820) / 100;
            return -20 + (32 * u * u);
        }
        if (y < 1920)
        {
            u = y - 1900;
            return -2.79 + (1.494119 * u) - (0.0598939 * u * u) + (0.0061966 * u * u * u) - (0.000197 * u * u * u * u);
        }
        if (y < 1941)
        {
            u = y - 1920;
            return 21.20 + (0.84493 * u) - (0.076100 * u * u) + (0.0020936 * u * u * u);
        }
        if (y < 1961)
        {
            u = y - 1950;
            return 29.07 + (0.407 * u) - (u * u / 233) + (u * u * u / 2547);
        }
        if (y < 1986)
        {
            u = y - 1975;
            return 45.45 + (1.067 * u) - (u * u / 260) - (u * u * u / 718);
        }
        if (y < 2005)
        {
            u = y - 2000;
            return 63.86 + (0.3345 * u) - (0.060374 * u * u) + (0.0017275 * u * u * u) + (0.000651814 * u * u * u * u) + (0.00002373599 * u * u * u * u * u);
        }
        if (y < 2050)
        {
            u = y - 2000;
            return 62.92 + (0.32217 * u) + (0.005589 * u * u);
        }
        u = (y - 1820) / 100;
        return -20 + (32 * u * u) - (0.5628 * (2150 - y));
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180;

    private static double Normal(double degrees)
    {
        var d = degrees % 360;
        return d < 0 ? d + 360 : d;
    }

    // Table 47.A's longitude terms: multiples of D, M, M′ and F, and the coefficient in millionths of a degree.
    private static readonly (int D, int M, int Mm, int F, double Coefficient)[] s_terms =
    [
        (0, 0, 1, 0, 6288774), (2, 0, -1, 0, 1274027), (2, 0, 0, 0, 658314), (0, 0, 2, 0, 213618),
        (0, 1, 0, 0, -185116), (0, 0, 0, 2, -114332), (2, 0, -2, 0, 58793), (2, -1, -1, 0, 57066),
        (2, 0, 1, 0, 53322), (2, -1, 0, 0, 45758), (0, 1, -1, 0, -40923), (1, 0, 0, 0, -34720),
        (0, 1, 1, 0, -30383), (2, 0, 0, -2, 15327), (0, 0, 1, 2, -12528), (0, 0, 1, -2, 10980),
        (4, 0, -1, 0, 10675), (0, 0, 3, 0, 10034), (4, 0, -2, 0, 8548), (2, 1, -1, 0, -7888),
        (2, 1, 0, 0, -6766), (1, 0, -1, 0, -5163), (1, 1, 0, 0, 4987), (2, -1, 1, 0, 4036),
        (2, 0, 2, 0, 3994), (4, 0, 0, 0, 3861), (2, 0, -3, 0, 3665), (0, 1, -2, 0, -2689),
        (2, 0, -1, 2, -2602), (2, -1, -2, 0, 2390), (1, 0, 1, 0, -2348), (2, -2, 0, 0, 2236),
        (0, 1, 2, 0, -2120), (0, 2, 0, 0, -2069), (2, -2, -1, 0, 2048), (2, 0, 1, -2, -1773),
        (2, 0, 0, 2, -1595), (4, -1, -1, 0, 1215), (0, 0, 2, 2, -1110), (3, 0, -1, 0, -892),
        (2, 1, 1, 0, -810), (4, -1, -2, 0, 759), (0, 2, -1, 0, -713), (2, 2, -1, 0, -700),
        (2, 1, -2, 0, 691), (2, -1, 0, -2, 596), (4, 0, 1, 0, 549), (0, 0, 4, 0, 537),
        (4, -1, 0, 0, 520), (1, 0, -2, 0, -487), (2, 1, 0, -2, -399), (0, 0, 2, -2, -381),
        (1, 1, 1, 0, 351), (3, 0, -2, 0, -340), (4, 0, -3, 0, 330), (2, -1, 2, 0, 327),
        (0, 2, 1, 0, -323), (1, 1, -1, 0, 299), (2, 0, 3, 0, 294),
    ];

    /// <summary>The time of a phase as text, for tests and messages: <c>2024-04-08 18:21</c>.</summary>
    internal static string Minute(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

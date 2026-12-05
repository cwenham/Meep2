using System.Globalization;

namespace Meep2.SDK.Messages;

/// <summary>
/// A moment measured on a monotonic clock, so it isn't thrown off when the system clock changes: the system's, or a
/// pipeline's own (<see cref="Modules.ModuleContext.Time"/>), such as the recording's clock in a replay (Q388).
/// </summary>
public readonly struct Deadline : IEquatable<Deadline>, IComparable<Deadline>
{
    private readonly TimeProvider? _clock;

    internal Deadline(long timestamp, TimeProvider? clock = null)
    {
        Timestamp = Math.Max(timestamp, 1);
        _clock = clock is null || ReferenceEquals(clock, TimeProvider.System) ? null : clock;
    }

    /// <summary>A timestamp on <see cref="Clock"/>, never 0, so 0 can mean "no deadline".</summary>
    internal long Timestamp { get; }

    /// <summary>The clock the deadline is on.</summary>
    internal TimeProvider Clock => _clock ?? TimeProvider.System;

    /// <summary>The deadline <paramref name="delay"/> from now, on the system's clock.</summary>
    public static Deadline After(TimeSpan delay) => After(delay, TimeProvider.System);

    /// <summary>The deadline <paramref name="delay"/> from now on <paramref name="clock"/>, such as a pipeline's.</summary>
    public static Deadline After(TimeSpan delay, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new(Add(clock.GetTimestamp(), delay, clock.TimestampFrequency), clock);
    }

    /// <summary>The deadline at a time on the system clock.</summary>
    public static Deadline At(DateTime time) => At(time, TimeProvider.System);

    /// <summary>The deadline at a time on <paramref name="clock"/>, such as a pipeline's.</summary>
    public static Deadline At(DateTime time, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return After(time.ToUniversalTime() - clock.GetUtcNow().UtcDateTime, clock);
    }

    /// <summary>Whether the deadline has passed.</summary>
    public bool HasPassed => Clock.GetTimestamp() >= Timestamp;

    /// <summary>Time left before the deadline, or zero if it has passed.</summary>
    public TimeSpan Remaining
    {
        get
        {
            var clock = Clock;
            var remaining = clock.GetElapsedTime(clock.GetTimestamp(), Timestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>The deadline as a time on its clock, for display.</summary>
    public DateTime ToUniversalTime()
    {
        var clock = Clock;
        return clock.GetUtcNow().UtcDateTime + clock.GetElapsedTime(clock.GetTimestamp(), Timestamp);
    }

    /// <summary>
    /// The same moment as a timestamp on <paramref name="clock"/>: as long from now there as it is from now on its own
    /// clock. A deadline made on the system's clock for a message in a pipeline on another keeps its time left.
    /// </summary>
    internal long TimestampOn(TimeProvider clock) =>
        ReferenceEquals(clock, Clock)
            ? Timestamp
            : Add(clock.GetTimestamp(), Clock.GetElapsedTime(Clock.GetTimestamp(), Timestamp), clock.TimestampFrequency);

    /// <summary>The earlier of two deadlines, where null means none.</summary>
    public static Deadline? Earliest(Deadline? first, Deadline? second) =>
        first is null ? second : second is null ? first : first.Value < second.Value ? first : second;

    /// <summary>The earlier of two timestamps, where 0 means none.</summary>
    internal static long Earliest(long first, long second) =>
        first == 0 ? second : second == 0 ? first : Math.Min(first, second);

    /// <inheritdoc/>
    public bool Equals(Deadline other) => Timestamp == other.Timestamp;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Deadline other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Timestamp.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(Deadline other) => Timestamp.CompareTo(other.Timestamp);

    /// <summary>The deadline as UTC time on the system clock, in ISO 8601 format.</summary>
    public override string ToString() => ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>True when both are the same moment.</summary>
    public static bool operator ==(Deadline left, Deadline right) => left.Equals(right);

    /// <summary>True when they're different moments.</summary>
    public static bool operator !=(Deadline left, Deadline right) => !left.Equals(right);

    /// <summary>True when <paramref name="left"/> comes first.</summary>
    public static bool operator <(Deadline left, Deadline right) => left.Timestamp < right.Timestamp;

    /// <summary>True when <paramref name="left"/> comes last.</summary>
    public static bool operator >(Deadline left, Deadline right) => left.Timestamp > right.Timestamp;

    /// <summary>True unless <paramref name="left"/> comes last.</summary>
    public static bool operator <=(Deadline left, Deadline right) => left.Timestamp <= right.Timestamp;

    /// <summary>True unless <paramref name="left"/> comes first.</summary>
    public static bool operator >=(Deadline left, Deadline right) => left.Timestamp >= right.Timestamp;

    // Adds a delay to a timestamp, stopping at the limits instead of overflowing.
    private static long Add(long timestamp, TimeSpan delay, long frequency)
    {
        var ticks = (Int128)delay.Ticks * frequency / TimeSpan.TicksPerSecond;
        var sum = timestamp + ticks;
        return sum > long.MaxValue ? long.MaxValue : sum < 1 ? 1 : (long)sum;
    }
}

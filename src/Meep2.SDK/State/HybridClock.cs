namespace Meep2.SDK.State;

/// <summary>
/// A hybrid logical clock's stamp (merging.md, Q589): the wall clock in Unix milliseconds, and a count that orders
/// stamps within the same millisecond, or while the wall clock is behind a stamp already seen.
/// </summary>
/// <param name="Ms">Unix milliseconds.</param>
/// <param name="Count">The count within <paramref name="Ms"/>.</param>
public readonly record struct HybridStamp(long Ms, int Count) : IComparable<HybridStamp>
{
    /// <summary>Before every real stamp.</summary>
    public static HybridStamp Zero { get; } = default;

    /// <inheritdoc/>
    public int CompareTo(HybridStamp other)
    {
        var ms = Ms.CompareTo(other.Ms);
        return ms != 0 ? ms : Count.CompareTo(other.Count);
    }

    /// <summary>Whether <paramref name="a"/> is later than <paramref name="b"/>.</summary>
    public static bool operator >(HybridStamp a, HybridStamp b) => a.CompareTo(b) > 0;

    /// <summary>Whether <paramref name="a"/> is earlier than <paramref name="b"/>.</summary>
    public static bool operator <(HybridStamp a, HybridStamp b) => a.CompareTo(b) < 0;

    /// <summary>Whether <paramref name="a"/> is as late as <paramref name="b"/> or later.</summary>
    public static bool operator >=(HybridStamp a, HybridStamp b) => a.CompareTo(b) >= 0;

    /// <summary>Whether <paramref name="a"/> is as early as <paramref name="b"/> or earlier.</summary>
    public static bool operator <=(HybridStamp a, HybridStamp b) => a.CompareTo(b) <= 0;

    /// <inheritdoc/>
    public override string ToString() => $"{Ms}.{Count}";
}

/// <summary>
/// A hybrid logical clock (Kulkarni and others, 2014; merging.md, Q589): stamps every write later than anything this
/// daemon wrote or saw from another daemon before it, and as close to the wall clock as that allows. Safe to use from
/// several threads.
/// </summary>
public sealed class HybridClock
{
    /// <summary>A stamp further ahead of the wall clock than this is merged, but doesn't move the clock (Q589).</summary>
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(1);

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private HybridStamp _last;

    /// <summary>A clock on <paramref name="time"/>, the system's unless given.</summary>
    public HybridClock(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Called, outside the clock's lock, with a stamp too far ahead to move the clock (Q589).</summary>
    public Action<HybridStamp>? TooFarAhead { get; set; }

    /// <summary>The last stamp given or seen.</summary>
    public HybridStamp Last
    {
        get
        {
            lock (_lock)
                return _last;
        }
    }

    /// <summary>A new stamp, later than every one before it.</summary>
    public HybridStamp Now()
    {
        var wall = _time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            _last = wall > _last.Ms ? new HybridStamp(wall, 0) : new HybridStamp(_last.Ms, checked(_last.Count + 1));
            return _last;
        }
    }

    /// <summary>
    /// Takes in a stamp from another daemon, so the next stamp here is later than it; unless it's more than
    /// <see cref="MaxAhead"/> ahead of the wall clock, when it's left out and <see cref="TooFarAhead"/> is told.
    /// </summary>
    public void Observe(HybridStamp seen)
    {
        var wall = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (seen.Ms - wall > (long)MaxAhead.TotalMilliseconds)
        {
            TooFarAhead?.Invoke(seen);
            return;
        }
        lock (_lock)
        {
            if (seen > _last)
                _last = seen;
        }
    }
}

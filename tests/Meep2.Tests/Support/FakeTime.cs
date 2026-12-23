namespace Meep2.Tests.Support;

/// <summary>
/// A clock that only moves when the test moves it (expect.md, Q388). Give it to a pipeline as
/// <see cref="Meep2.Runtime.PipelineOptions.Time"/>; its timers, and so the modules' flushes and Interval's ticks, fire
/// as <see cref="Advance"/> passes their times, in order. Its timers refuse a wait too long for the system's own, so a
/// test finds one that would fail on a real clock.
/// </summary>
public sealed class FakeTime : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<Timer> _timers = [];
    private long _ticks;

    /// <summary>The time every fake clock starts at.</summary>
    public static DateTimeOffset Start { get; } = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    /// <summary>How many timers are set to fire.</summary>
    public int TimerCount
    {
        get
        {
            lock (_lock)
                return _timers.Count(t => t.DueAt is not null);
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
            return Start.AddTicks(_ticks);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_lock)
            return _ticks;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on, firing each timer whose time comes, in order, as the clock reaches it.</summary>
    public void Advance(TimeSpan by)
    {
        long end;
        lock (_lock)
            end = _ticks + by.Ticks;
        while (true)
        {
            Timer? next;
            lock (_lock)
            {
                next = _timers.Where(t => t.DueAt is { } due && due <= end).MinBy(t => t.DueAt);
                if (next is null)
                {
                    _ticks = end;
                    return;
                }
                _ticks = Math.Max(_ticks, next.DueAt!.Value);
                next.DueAt = next.Period is { } period ? _ticks + Math.Max(period.Ticks, 1) : null;
            }
            next.Fire();
        }
    }

    private sealed class Timer(FakeTime time, TimerCallback callback, object? state) : ITimer
    {
        public long? DueAt { get; set; }

        public TimeSpan? Period { get; set; }

        public void Fire() => callback(state);

        // The longest wait the system's timers take, about 49.7 days.
        private static readonly TimeSpan s_longest = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(dueTime, s_longest);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(period, s_longest);
            lock (time._lock)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : time._ticks + Math.Max(dueTime.Ticks, 0);
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
                if (!time._timers.Contains(this))
                    time._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (time._lock)
                time._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

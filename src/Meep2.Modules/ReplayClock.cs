namespace Meep2.Modules;

/// <summary>
/// The clock a replayed pipeline runs on (<c>meep run --replay</c>, Q433): it reads the time each recorded message
/// was made as that message is replayed, and moves only when the replay moves it. Timers fire as it passes their times,
/// in order, each once the pipeline has dealt with what came before, so <c>Batch within=</c>, <c>Expect every=</c> and
/// an <c>Interval</c> that wasn't recorded behave as they did on the day, and a day's traffic replays in seconds.
/// </summary>
public sealed class ReplayClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private readonly DateTime _start;
    private long _ticks;

    /// <param name="start">The time it starts at, in UTC: when the recording started.</param>
    public ReplayClock(DateTime start) => _start = DateTime.SpecifyKind(start, DateTimeKind.Utc);

    /// <summary>How many timers are set to fire.</summary>
    public int TimerCount
    {
        get
        {
            lock (_lock)
                return _timers.Count(t => t.DueAt is not null);
        }
    }

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
            return new DateTimeOffset(_start.AddTicks(_ticks), TimeSpan.Zero);
    }

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override long GetTimestamp()
    {
        lock (_lock)
            return _ticks;
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Moves the clock on to <paramref name="time"/>, firing each timer whose time comes on the way, in order, as the
    /// clock reaches it. Before each, and before it settles on <paramref name="time"/>, it waits for
    /// <paramref name="quiet"/>, so what the pipeline was doing happens before the clock moves past it. A time before
    /// the clock's own leaves it where it is.
    /// </summary>
    /// <param name="time">The time to move to, in UTC.</param>
    /// <param name="quiet">Completes once the pipeline has nothing left to do for now (<c>Pipeline.WhenQuietAsync</c>).</param>
    /// <param name="cancellationToken">Stops it moving.</param>
    public async Task MoveToAsync(DateTime time, Func<CancellationToken, Task> quiet, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(quiet);
        var end = time.ToUniversalTime().Ticks - _start.Ticks;
        var fired = false;
        while (true)
        {
            if (Due(end) is null)
                break;
            await quiet(cancellationToken).ConfigureAwait(false);
            Timer? next;
            lock (_lock)
            {
                next = Due(end);
                if (next is null)
                    break;
                _ticks = Math.Max(_ticks, next.DueAt!.Value);
                next.DueAt = next.Period is { } period ? _ticks + Math.Max(period.Ticks, 1) : null;
            }
            next.Fire();
            fired = true;
        }
        if (fired)
            await quiet(cancellationToken).ConfigureAwait(false);
        lock (_lock)
            _ticks = Math.Max(_ticks, end);
    }

    // The first timer due by end, if any.
    private Timer? Due(long end)
    {
        lock (_lock)
        {
            Timer? first = null;
            foreach (var timer in _timers)
            {
                if (timer.DueAt is { } due && due <= end && (first is null || due < first.DueAt))
                    first = timer;
            }
            return first;
        }
    }

    private sealed class Timer(ReplayClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long? DueAt { get; set; }

        public TimeSpan? Period { get; set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._ticks + Math.Max(dueTime.Ticks, 0);
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
                if (!clock._timers.Contains(this))
                    clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._lock)
                clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

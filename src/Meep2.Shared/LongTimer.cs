namespace Meep2.Shared;

/// <summary>
/// A timer that can wait longer than .NET's own, which refuse more than about 49.7 days. A longer wait is made in
/// steps, each measured from where the wait began, so they don't add up to a late one. A wait .NET's timers can take is
/// left to them.
/// </summary>
/// <remarks>
/// It takes each step as the clock reaches the last, on the clock's own thread, so a clock moved on by hand, as in a
/// test or a replay, goes through a long wait in one move.
/// </remarks>
public sealed class LongTimer : IDisposable
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Action _callback;
    private readonly ITimer _timer;
    private readonly TimeSpan _wait;
    private readonly bool _steps;
    private long _from;
    private TimeSpan _due; // how long after _from it's next due
    private bool _disposed;

    /// <summary>The longest wait .NET's own timers take.</summary>
    public static TimeSpan Longest { get; } = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Makes a timer that calls back once it's been started and has waited. It doesn't run until <see cref="Start"/>.</summary>
    /// <param name="time">The clock to wait on.</param>
    /// <param name="wait">How long to wait. Less than zero is taken as zero.</param>
    /// <param name="callback">What to call when it's due.</param>
    public LongTimer(TimeProvider time, TimeSpan wait, Action callback)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(callback);
        _time = time;
        _wait = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        _steps = _wait > Longest;
        _callback = callback;
        _timer = time.CreateTimer(static timer => ((LongTimer)timer!).Fired(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Whether it calls back again each time the same wait has passed, until it's disposed. Once, unless set.</summary>
    public bool Repeats { get; init; }

    /// <summary>The longest step to make a long wait in. <see cref="Longest"/>, for the fewest, unless set.</summary>
    public TimeSpan Step
    {
        get;
        init => field = value >= TimeSpan.FromMilliseconds(1) && value <= Longest
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Step), "A step must be from a millisecond to the longest a timer can wait.");
    } = Longest;

    /// <summary>Starts waiting. Call it once.</summary>
    /// <exception cref="ArgumentOutOfRangeException">It repeats, and more often than every millisecond.</exception>
    public void Start()
    {
        if (Repeats)
            ArgumentOutOfRangeException.ThrowIfLessThan(_wait, TimeSpan.FromMilliseconds(1), "wait");
        lock (_lock)
        {
            if (!_steps)
            {
                _timer.Change(_wait, Repeats ? _wait : Timeout.InfiniteTimeSpan);
                return;
            }
            _from = _time.GetTimestamp();
            _due = _wait;
            TakeStep(_due);
        }
    }

    /// <summary>Waits as <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> does, for any length of time.</summary>
    /// <param name="wait">How long to wait. Less than zero is taken as zero.</param>
    /// <param name="time">The clock to wait on.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public static Task DelayAsync(TimeSpan wait, TimeProvider time, CancellationToken cancellationToken) =>
        DelayAsync(wait, time, Longest, cancellationToken);

    /// <summary>Waits as <see cref="DelayAsync(TimeSpan, TimeProvider, CancellationToken)"/> does, in steps no longer than <paramref name="step"/> if it's a long wait.</summary>
    /// <param name="wait">How long to wait. Less than zero is taken as zero.</param>
    /// <param name="time">The clock to wait on.</param>
    /// <param name="step">The longest step to make a long wait in.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public static async Task DelayAsync(TimeSpan wait, TimeProvider time, TimeSpan step, CancellationToken cancellationToken)
    {
        // Whoever waits goes on at once on the clock's own thread, as after Task.Delay.
        var due = new TaskCompletionSource();
        using var timer = new LongTimer(time, wait, () => due.TrySetResult()) { Step = step };
        timer.Start();
        await due.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
            _disposed = true;
        _timer.Dispose();
    }

    private void Fired()
    {
        if (_steps)
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                var now = _time.GetTimestamp();
                var passed = _time.GetElapsedTime(_from, now);
                if (passed < _due)
                {
                    TakeStep(_due - passed);
                    return;
                }
                if (Repeats)
                {
                    // Due a whole number of waits after it began, however late this one was, leaving out any missed.
                    _from = now;
                    _due = _wait - TimeSpan.FromTicks((passed - _due).Ticks % _wait.Ticks);
                    TakeStep(_due);
                }
            }
        }
        _callback();
    }

    // Rounded up to a millisecond, since timers drop what's less and would fire early.
    private void TakeStep(TimeSpan left) =>
        _timer.Change(left < Step ? TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)) : Step, Timeout.InfiniteTimeSpan);
}

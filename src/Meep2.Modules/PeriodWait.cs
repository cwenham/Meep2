using System.Threading.Channels;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Waits for each period to pass, as <see cref="PeriodicTimer"/> does, for periods of any length. Periods that pass
/// while nobody waits count as one.
/// </summary>
internal sealed class PeriodWait : IDisposable
{
    // Whoever waits goes on at once on the clock's own thread, as with PeriodicTimer, so a clock moved on several periods
    // in one go gives a tick for each.
    private readonly Channel<bool> _due = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = true,
    });
    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _step;
    private LongTimer _timer;
    private bool _disposed;

    /// <summary>Starts the first period.</summary>
    /// <param name="period">How long each is.</param>
    /// <param name="time">The clock to wait on.</param>
    /// <param name="step">The longest step to make a long wait in.</param>
    public PeriodWait(TimeSpan period, TimeProvider time, TimeSpan step)
    {
        _time = time;
        _step = step;
        _timer = Begin(period);
    }

    /// <summary>Changes the period, starting a new one now. Does nothing once disposed.</summary>
    public void Change(TimeSpan period)
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            var next = Begin(period); // first, so one that's refused leaves the old one going
            _timer.Dispose();
            _timer = next;
        }
    }

    /// <summary>Completes when the next period has passed.</summary>
    public async ValueTask NextAsync(CancellationToken cancellationToken) =>
        await _due.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }

    private LongTimer Begin(TimeSpan period)
    {
        var timer = new LongTimer(_time, period, () => _due.Writer.TryWrite(true)) { Repeats = true, Step = _step };
        timer.Start();
        return timer;
    }
}

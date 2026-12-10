using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// Emits a <see cref="Tick"/> straight away, then again every period, until stopped or until it has emitted
/// <c>count</c> ticks. In Meeplang: <c>Interval 1m</c> or <c>Interval 500ms count=3</c>. Ticks are numbered from 1, or
/// from <c>count-start</c>, as in <c>Interval 1s count-start=0</c>.
/// </summary>
/// <remarks>
/// Its last tick's number and time are saved with the pipeline's state. After a restart it carries on the same
/// schedule: <c>missed=one</c> (the default) emits one tick at once for the periods it missed, numbered as if none were;
/// <c>skip</c> carries on with the next tick due; <c>all</c> emits every tick missed, at once, up to 1,000 (Q420). One
/// that reached its <c>count</c> stays finished (Q508).
/// </remarks>
[Verb("Interval")]
[StateMerges(false)]
[Emits(typeof(Tick))]
public sealed class Interval(IntervalParameters parameters) : ASource, IReconfigurable<IntervalParameters>
{
    private volatile IntervalParameters _parameters = parameters;
    private volatile PeriodicTimer? _timer;

    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var time = context.Time;
        var mark = context.State.Value<IntervalMark>("tick");
        long count;
        if (mark.HasValue)
        {
            // Restarted: carry on from the last tick saved, once the clock can be believed (Q419, Q420).
            await context.State.ClockReady.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (CatchUp(context, mark) is not { } carried)
                return;
            count = carried;
            // Keep the old schedule's phase: the next tick is due a period after the last one was.
            var due = mark.Value.Last + _parameters.Period - time.GetUtcNow().UtcDateTime;
            if (due > TimeSpan.Zero)
                await Task.Delay(due, time, cancellationToken).ConfigureAwait(false);
            EmitTick(context, ++count);
            mark.Value = new IntervalMark(count, time.GetUtcNow().UtcDateTime);
        }
        else
        {
            count = 1;
            EmitTick(context, count);
            mark.Value = new IntervalMark(count, time.GetUtcNow().UtcDateTime);
        }
        if (count >= _parameters.Count)
            return;

        using var timer = new PeriodicTimer(_parameters.Period, time);
        _timer = timer;
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            EmitTick(context, ++count);
            mark.Value = new IntervalMark(count, time.GetUtcNow().UtcDateTime);
            if (count >= _parameters.Count)
                return;
        }
    }

    private void EmitTick(ModuleContext context, long count)
    {
        var current = _parameters;
        context.Emit(new Tick(current.CountStart + count - 1) { Payload = current.Payload });
    }

    // After a restart: ticks for the periods missed, as missed= says. Returns the count, or null if count= is reached.
    private long? CatchUp(ModuleContext context, StateValue<IntervalMark> mark)
    {
        var parameters = _parameters;
        var (count, last) = mark.Value;
        if (count >= parameters.Count)
            return null; // finished before the restart, and stays finished (Q508)
        var now = context.Time.GetUtcNow().UtcDateTime;
        var periods = now > last ? (now - last).Ticks / parameters.Period.Ticks : 0;
        if (periods > 0)
        {
            var limit = parameters.Count is { } most ? Math.Min(periods, most - count) : periods;
            switch (parameters.Missed)
            {
                case IntervalMissed.One:
                    count += limit;
                    EmitTick(context, count);
                    break;
                case IntervalMissed.Skip:
                    count += limit;
                    break;
                case IntervalMissed.All:
                    var each = Math.Min(limit, MostMissed);
                    for (var i = 0; i < each; i++)
                        EmitTick(context, ++count);
                    if (limit > each)
                    {
                        context.Notice($"missed {limit:N0} ticks while it wasn't running, and emitted the first {MostMissed:N0} of them");
                        count += limit - each;
                    }
                    break;
            }
            last += TimeSpan.FromTicks(parameters.Period.Ticks * periods);
            mark.Value = new IntervalMark(count, last);
            if (count >= parameters.Count)
                return null;
        }
        return count;
    }

    // The most missed ticks missed=all emits at once.
    private const long MostMissed = 1000;

    /// <summary>
    /// Takes a new period, count, count start and payload while it runs, carrying on its count (Q121). A new count it
    /// has already reached ends it at the next tick, and a new count start numbers the ticks after it from there.
    /// </summary>
    public bool ParametersChanged(IntervalParameters old, IntervalParameters next)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(next);
        _parameters = next;
        if (next.Period != old.Period && _timer is { } timer)
        {
            try
            {
                timer.Period = next.Period;
            }
            catch (ObjectDisposedException)
            {
                // It has finished meanwhile.
            }
        }
        return true;
    }
}

/// <summary>Parameters for <see cref="Interval"/>.</summary>
public sealed record IntervalParameters
{
    /// <summary>How long between ticks.</summary>
    [Positional]
    public required TimeSpan Period
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Period), "The period must be longer than zero.");
    }

    /// <summary>How many ticks to emit before finishing. Without it, Interval runs until stopped.</summary>
    public long? Count
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Count), "The count must be at least 1.");
    }

    /// <summary>
    /// The number of the first tick, such as 0 to match Enumerate's index (Q163). 1 unless set. It doesn't change how
    /// many ticks <see cref="Count"/> emits.
    /// </summary>
    public long CountStart { get; init; } = 1;

    /// <summary>Text to put in each tick, for telling intervals apart.</summary>
    public string? Payload { get; init; }

    /// <summary>What a restart does about the ticks missed while the pipeline wasn't running (Q420). <see cref="IntervalMissed.One"/> unless set.</summary>
    public IntervalMissed Missed { get; init; }
}

/// <summary>What <see cref="Interval"/> does about ticks missed while its pipeline wasn't running.</summary>
public enum IntervalMissed
{
    /// <summary>One tick at once, numbered as if none were missed, then on schedule, as <c>anacron</c> does.</summary>
    One,

    /// <summary>Carry on with the next tick due.</summary>
    Skip,

    /// <summary>Every tick missed, at once, up to 1,000.</summary>
    All,
}

/// <summary>Interval's saved state: how many ticks it has counted, and when the last was due, in UTC.</summary>
/// <param name="Count">How many periods it has counted, ticks it skipped included.</param>
/// <param name="Last">When the last tick was due, in UTC.</param>
public readonly record struct IntervalMark(long Count, DateTime Last) : IStateEntry<IntervalMark>
{
    /// <inheritdoc/>
    public static IntervalMark Read(StateReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new(reader.ReadInt64(), reader.ReadUtc() ?? DateTime.UnixEpoch);
    }

    /// <inheritdoc/>
    public void Write(StateWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt64(Count);
        writer.WriteUtc(Last);
    }
}

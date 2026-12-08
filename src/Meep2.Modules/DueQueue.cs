using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>Something with a time it's due, by the pipeline's clock, that can stop counting before then.</summary>
/// <param name="due">When it's due, as a timestamp of <see cref="ModuleContext.Time"/>.</param>
internal abstract class Scheduled(long due)
{
    /// <summary>When it's due, as a timestamp of <see cref="ModuleContext.Time"/>.</summary>
    public long Due { get; } = due;

    /// <summary>Whether it no longer counts, as a message that found its partner, or a time a key's newer one replaced.</summary>
    public bool Gone { get; set; }
}

/// <summary>
/// What comes due, soonest first, for a module that acts when a time passes, as Zip and Expect do. It asks the
/// runtime for one flush at a time, at the soonest due (<see cref="ModuleContext.FlushAfter"/>). Items that stop
/// counting are marked <see cref="Scheduled.Gone"/> rather than taken out, skipped when they reach the front, and
/// cleared out by <see cref="Compact"/> when they're most of the queue.
/// </summary>
internal sealed class DueQueue<T>
    where T : Scheduled
{
    private readonly PriorityQueue<T, long> _queue = new();
    private long _flushAt = long.MaxValue;

    /// <summary>How many items are queued, gone ones included.</summary>
    public int Count => _queue.Count;

    /// <summary>The pipeline's time now, as a timestamp.</summary>
    public static long Now(ModuleContext context) => context.Time.GetTimestamp();

    /// <summary>The timestamp a while after <paramref name="from"/>, or the furthest there is.</summary>
    public static long After(ModuleContext context, long from, TimeSpan time)
    {
        var ticks = time.TotalSeconds * context.Time.TimestampFrequency;
        return ticks >= long.MaxValue - from ? long.MaxValue - 1 : from + (long)ticks;
    }

    /// <summary>The time between two timestamps.</summary>
    public static TimeSpan Between(ModuleContext context, long from, long to) => context.Time.GetElapsedTime(from, to);

    /// <summary>The pipeline's time at a timestamp, in UTC.</summary>
    public static DateTime TimeAt(ModuleContext context, long timestamp) =>
        (context.Time.GetUtcNow() - Between(context, timestamp, Now(context))).UtcDateTime;

    /// <summary>The timestamp for a time in UTC, such as one saved before a restart.</summary>
    public static long At(ModuleContext context, DateTime utc) =>
        After(context, Now(context), utc - context.Time.GetUtcNow().UtcDateTime);

    /// <summary>Queues an item, and asks for a flush when it's due, unless one is due sooner. One due never is ignored.</summary>
    public void Add(T item, ModuleContext context)
    {
        if (item.Due == long.MaxValue)
            return;
        _queue.Enqueue(item, item.Due);
        FlushBy(item.Due, context);
    }

    /// <summary>
    /// Takes the next item that's due by now, skipping gone ones; or, when none is, asks for a flush when the next one
    /// will be, and returns null.
    /// </summary>
    public T? TakeDue(ModuleContext context)
    {
        // The flush asked for has come, if this is it: a timer's delay is rounded to whole milliseconds, so it can come
        // a little before the item it was for is due, and FlushBy must ask again rather than wait for itself.
        _flushAt = long.MaxValue;
        var now = Now(context);
        while (_queue.TryPeek(out var next, out var due))
        {
            if (next.Gone)
            {
                _queue.Dequeue();
                continue;
            }
            if (due > now)
            {
                FlushBy(due, context);
                return null;
            }
            return _queue.Dequeue();
        }
        return null;
    }

    /// <summary>Empties the queue, as when the module has nothing left waiting.</summary>
    public void Clear()
    {
        _queue.Clear();
        _flushAt = long.MaxValue;
    }

    /// <summary>Rebuilds the queue without gone items once they're most of it, so it can't grow while few items count.</summary>
    /// <param name="live">How many items still count.</param>
    public void Compact(int live)
    {
        if (_queue.Count <= 2 * live + 64)
            return;
        var kept = _queue.UnorderedItems.Where(i => !i.Element.Gone).ToList();
        _queue.Clear();
        _queue.EnqueueRange(kept);
    }

    // Asks for a flush by a time, unless one is already due sooner and hasn't happened yet.
    private void FlushBy(long due, ModuleContext context)
    {
        var now = Now(context);
        if (_flushAt > now && due >= _flushAt)
            return;
        _flushAt = due;
        context.FlushAfter(due > now ? Between(context, now, due) : TimeSpan.Zero);
    }
}

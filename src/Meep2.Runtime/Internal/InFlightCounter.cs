namespace Meep2.Runtime.Internal;

/// <summary>
/// Counts everything that keeps a pipeline alive: messages in buffers and handlers, running sources, and the
/// startup hold. The pipeline halts when it reaches zero.
/// </summary>
/// <remarks>
/// Sources, and live changes, which wait for the sources they remove, are counted apart from the rest, in the upper bits
/// of the same number, so one read tells whether they're all that's left.
/// </remarks>
internal sealed class InFlightCounter
{
    private const long HaltedCount = long.MinValue / 2;

    // One source. Everything else is counted below it, with room for a trillion.
    private const long Source = 1L << 40;

    private long _count;

    /// <summary>Whether sources are still running, or a live change is, and nothing else keeps the pipeline alive.</summary>
    public bool OnlySources => Volatile.Read(ref _count) is > 0 and var count && count % Source == 0;

    public void Add() => Interlocked.Increment(ref _count);

    /// <summary>Counts a source, or a live change, until <see cref="ReleaseSource"/>.</summary>
    public void AddSource() => Interlocked.Add(ref _count, Source);

    /// <summary>Adds a count unless the pipeline has halted. Returns whether it did.</summary>
    public bool TryAdd()
    {
        while (true)
        {
            var count = Volatile.Read(ref _count);
            if (count < 0)
                return false;
            if (Interlocked.CompareExchange(ref _count, count + 1, count) == count)
                return true;
        }
    }

    /// <summary>Releases one count. Returns true when the count reaches zero, so the pipeline may halt.</summary>
    public bool Release() => Interlocked.Decrement(ref _count) == 0;

    /// <summary>Releases a source's count, or a live change's. Returns true when the count reaches zero, so the pipeline may halt.</summary>
    public bool ReleaseSource() => Interlocked.Add(ref _count, -Source) == 0;

    /// <summary>Halts, if the count is still zero. Returns true exactly once.</summary>
    public bool TryHalt() => Interlocked.CompareExchange(ref _count, HaltedCount, 0) == 0;
}

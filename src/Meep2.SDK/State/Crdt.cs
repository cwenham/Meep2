namespace Meep2.SDK.State;

/// <summary>One daemon's part of a <see cref="PnCounter"/>: everything it has added, and everything it has taken away.</summary>
/// <param name="Replica">The daemon's ID.</param>
/// <param name="Added">What it has added, in all.</param>
/// <param name="Taken">What it has taken away, in all.</param>
public readonly record struct CounterPart(string Replica, long Added, long Taken);

/// <summary>
/// A counter that several daemons add to and take from at once, and that merges (merging.md, Q588): a
/// positive-negative counter, each daemon keeping its own two running totals. Its value is every daemon's added less
/// every daemon's taken away. Merging keeps each daemon's larger totals, so it doesn't matter in what order, or how
/// often, counters are merged.
/// </summary>
/// <remarks>Not safe to use from several threads at once.</remarks>
public sealed class PnCounter
{
    private CounterPart[] _parts;

    /// <summary>A counter at zero, which no daemon has written.</summary>
    public PnCounter()
    {
        _parts = [];
    }

    /// <summary>A counter of these parts, one for each daemon.</summary>
    public PnCounter(IEnumerable<CounterPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        _parts = [];
        foreach (var part in parts)
            Merge(part);
    }

    /// <summary>Each daemon's part, in order of its ID.</summary>
    public IReadOnlyList<CounterPart> Parts => _parts;

    /// <summary>Its value: what every daemon added, less what every daemon took away.</summary>
    public long Value { get; private set; }

    /// <summary>Adds <paramref name="amount"/>, or takes it away if it's less than zero, as <paramref name="replica"/>.</summary>
    public void Add(string replica, long amount)
    {
        ArgumentNullException.ThrowIfNull(replica);
        if (amount == 0)
            return;
        var i = IndexOf(replica);
        if (i < 0)
        {
            i = ~i;
            _parts = [.. _parts[..i], new CounterPart(replica, 0, 0), .. _parts[i..]];
        }
        var part = _parts[i];
        _parts[i] = amount > 0 ? part with { Added = checked(part.Added + amount) } : part with { Taken = checked(part.Taken - amount) };
        Value = checked(Value + amount);
    }

    /// <summary>
    /// Brings it back to zero as far as this daemon has seen, by taking away its value as <paramref name="replica"/>:
    /// what another daemon added and this one hasn't seen yet stays, once it's merged.
    /// </summary>
    public void Reset(string replica) => Add(replica, -Value);

    /// <summary>Merges one daemon's part in. Returns whether it changed anything.</summary>
    public bool Merge(CounterPart part)
    {
        ArgumentNullException.ThrowIfNull(part.Replica);
        if (part.Added < 0 || part.Taken < 0)
            throw new ArgumentOutOfRangeException(nameof(part), "A counter's part never goes below zero.");
        var i = IndexOf(part.Replica);
        if (i < 0)
        {
            if (part.Added == 0 && part.Taken == 0)
                return false;
            i = ~i;
            _parts = [.. _parts[..i], part, .. _parts[i..]];
            Value = checked(Value + part.Added - part.Taken);
            return true;
        }
        var held = _parts[i];
        var added = Math.Max(held.Added, part.Added);
        var taken = Math.Max(held.Taken, part.Taken);
        if (added == held.Added && taken == held.Taken)
            return false;
        _parts[i] = new CounterPart(held.Replica, added, taken);
        Value = checked(Value + (added - held.Added) - (taken - held.Taken));
        return true;
    }

    /// <summary>Merges another counter in. Returns whether it changed anything.</summary>
    public bool Merge(PnCounter other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var changed = false;
        foreach (var part in other._parts)
            changed |= Merge(part);
        return changed;
    }

    /// <summary>A copy of it.</summary>
    public PnCounter Clone() => new() { _parts = [.. _parts], Value = Value };

    /// <summary>Whether it has the same parts as <paramref name="other"/>.</summary>
    public bool SameAs(PnCounter other) => other is not null && _parts.AsSpan().SequenceEqual(other._parts);

    private int IndexOf(string replica)
    {
        int low = 0, high = _parts.Length - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var c = string.CompareOrdinal(_parts[mid].Replica, replica);
            if (c == 0)
                return mid;
            if (c < 0)
                low = mid + 1;
            else
                high = mid - 1;
        }
        return ~low;
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Value} [{string.Join(", ", _parts.Select(p => $"{p.Replica}: +{p.Added} -{p.Taken}"))}]";
}

/// <summary>
/// A value that several daemons write, where the latest wins (merging.md, Q588, Q595): ordered by its rank, then by its
/// clock stamp, then by the ID of the daemon that wrote it. A removal is kept too, as a tombstone, so it wins over the
/// writes before it (Q596). Merging takes the higher of two, which doesn't depend on order or repeats.
/// </summary>
/// <param name="Rank">What orders it before its stamp does, such as when an <c>Expect</c> key was seen; 0 when nothing does.</param>
/// <param name="Stamp">When it was written, by the writer's hybrid clock.</param>
/// <param name="Replica">The daemon that wrote it.</param>
/// <param name="Removed">Whether it's a tombstone, holding no value.</param>
/// <param name="Value">The value, unless it's a tombstone.</param>
/// <typeparam name="T">The value's type.</typeparam>
public sealed record LatestValue<T>(long Rank, HybridStamp Stamp, string Replica, bool Removed, T? Value)
{
    /// <summary>Whether it's later than <paramref name="other"/>, and so wins over it.</summary>
    public bool After(LatestValue<T> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Rank != other.Rank)
            return Rank > other.Rank;
        var stamp = Stamp.CompareTo(other.Stamp);
        return stamp != 0 ? stamp > 0 : string.CompareOrdinal(Replica, other.Replica) > 0;
    }

    /// <summary>The later of two, which is the merge of them.</summary>
    public static LatestValue<T> Merge(LatestValue<T> a, LatestValue<T> b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return b.After(a) ? b : a;
    }
}

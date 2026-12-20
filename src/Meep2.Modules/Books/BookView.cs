using System.Collections;
using Meep2.SDK.Library;

namespace Meep2.Modules.Books;

/// <summary>How Enumerate orders a book (library-expansion.md, Q716).</summary>
public enum BookSort
{
    /// <summary>From the smallest of the field up: A to Z, shortest first, earliest first.</summary>
    Ascending,

    /// <summary>From the largest of the field down.</summary>
    Descending,

    /// <summary>
    /// In a random order, a new one for each pass through the book, so stepping draws every item once before any
    /// comes again (Q755). <c>seed=</c> gives the same orders every time.
    /// </summary>
    Shuffled,
}

/// <summary>
/// What Enumerate reads of a book once its parameters have filtered and sorted it (Q716, Q717): the places of the
/// items it shows, in the order it shows them. Filtering comes before indexing, so <c>index=</c> and Enumerate's own
/// count are places in this view, and wrap within it.
/// </summary>
public sealed class BookView
{
    private readonly long[]? _places; // null: every item, in the book's order

    private BookView(Book book, long[]? places, long start)
    {
        Book = book;
        _places = places;
        Start = start;
    }

    /// <summary>The book.</summary>
    public Book Book { get; }

    /// <summary>How many items it shows, or null for a sequence without end.</summary>
    public long? Count => _places is not null ? _places.Length : Book.Count is { } count ? count - Start : null;

    /// <summary>Where a sequence starts, as <c>from=</c> says: its first item's place in the book.</summary>
    public long Start { get; }

    /// <summary>The item at a place in the view.</summary>
    public BookItem ItemAt(long place) => Book.ItemAt(_places is null ? Start + place : _places[place]);

    /// <summary>The items in the view's order.</summary>
    public IEnumerable<BookItem> Items() => _places is null ? Book.ItemsFrom(Start) : _places.Select(Book.ItemAt);

    /// <summary>
    /// The view these settings give, or why they don't fit the book: written to follow "Enumerate", as in "can't sort
    /// Primes, which has no end".
    /// </summary>
    public static (BookView? View, string? Problem) Of(Book book, ViewSettings settings)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(settings);
        if (book.Count is null)
            return Sequence(book, settings);

        if (settings.Sort == BookSort.Shuffled && settings.SortBy is not null)
            return (null, "can't shuffle by a field: sort=shuffled takes no sort-by=.");
        var field = settings.SortBy is { } sortBy ? book.Field(sortBy) : null;
        if (settings.SortBy is { } named && field is null)
            return (null, $"can't sort {book.Name} by {named}: its items have " + Fields(book) + ".");
        field ??= book.OrderField is { } order ? book.Field(order) : book.Field(nameof(BookItem.Text));
        if (field is not { IsOrdered: true } && (settings.Sort is BookSort.Ascending or BookSort.Descending || settings.From is not null || settings.To is not null))
            return (null, $"can't put {book.Name}'s {field?.Name} in order, so it can't sort or bound by it.");

        var countries = book.Field("Countries") ?? book.Field("Country");
        if (settings.Countries.Count > 0 && countries is null)
            return (null, $"can't choose {book.Name}'s items by country: they have none.");
        var from = settings.From?.As(field!.Type);
        if (settings.From is { } fromText && from is null)
            return (null, $"needs from= to be {Describe(field!.Type)}, as {book.Name}'s {field!.Name} is, and {fromText} isn't.");
        var to = settings.To?.As(field!.Type);
        if (settings.To is { } toText && to is null)
            return (null, $"needs to= to be {Describe(field!.Type)}, as {book.Name}'s {field!.Name} is, and {toText} isn't.");

        var filtered = settings.Countries.Count > 0 || from is not null || to is not null || settings.Where is not null;
        var reordered = settings.Sort is { } sort and not BookSort.Shuffled
            && !(field!.Name == book.OrderField && (sort == BookSort.Descending) == book.OrderDescending);
        if (!filtered && !reordered)
            return (new BookView(book, null, 0), null);

        List<(long Place, object? Key)> chosen;
        try
        {
            chosen = [.. book.ItemsFrom(0)
                .Where(item => settings.Countries.Count == 0 || InCountry(countries!.Get(item), settings.Countries))
                .Where(item => from is null || Compare(field!.Get(item), from) >= 0)
                .Where(item => to is null || Compare(field!.Get(item), to) <= 0)
                .Where(item => settings.Where?.Test(item) ?? true)
                .Select(item => (item.Index, reordered ? field!.Get(item) : null))];
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidCastException or ArgumentException)
        {
            return (null, $"couldn't filter {book.Name}: {exception.Message.TrimEnd('.')}.");
        }
        if (chosen.Count == 0)
            return (null, $"leaves nothing of {book.Name} with these filters.");
        if (reordered)
        {
            // Ordered by the field, stably, with items that have none at the end either way.
            var comparer = Comparer<object?>.Create(Compare);
            var ordered = chosen.Select((c, i) => (c, i)).OrderBy(x => x.c.Key is null);
            ordered = settings.Sort == BookSort.Descending ? ordered.ThenByDescending(x => x.c.Key, comparer) : ordered.ThenBy(x => x.c.Key, comparer);
            chosen = [.. ordered.ThenBy(x => x.i).Select(x => x.c)];
        }
        return (new BookView(book, [.. chosen.Select(c => c.Place)], 0), null);
    }

    // A sequence without end can only be started somewhere.
    private static (BookView? View, string? Problem) Sequence(Book book, ViewSettings settings)
    {
        if (settings.Sort is not null || settings.SortBy is not null)
            return (null, $"can't {(settings.Sort == BookSort.Shuffled ? "shuffle" : "sort")} {book.Name}, which has no end.");
        if (settings.To is not null || settings.Where is not null || settings.Countries.Count > 0)
            return (null, $"can only start {book.Name} somewhere, with from=, since it has no end: to=, where= and country= would never finish.");
        if (settings.From is not { } from)
            return (new BookView(book, null, 0), null);
        if (book is not ISequence sequence)
            return (null, $"can't start {book.Name} anywhere but its first item.");
        try
        {
            object bound = from.Number is { } number ? number : from.Text;
            return (new BookView(book, null, sequence.PlaceFrom(bound)), null);
        }
        catch (ArgumentException exception)
        {
            return (null, $"can't start there: {exception.Message.TrimEnd('.')}.");
        }
    }

    private static bool InCountry(object? value, IReadOnlyCollection<string> countries) => value switch
    {
        string country => countries.Contains(country, StringComparer.OrdinalIgnoreCase),
        IEnumerable list => list.OfType<string>().Any(c => countries.Contains(c, StringComparer.OrdinalIgnoreCase)),
        _ => false,
    };

    private static int Compare(object? left, object? right) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string a, string b) => StringComparer.OrdinalIgnoreCase.Compare(a, b),
        (IComparable a, _) when a.GetType() == right.GetType() => a.CompareTo(right),
        _ => Convert.ToDecimal(left, System.Globalization.CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, System.Globalization.CultureInfo.InvariantCulture)),
    };

    private static string Fields(Book book)
    {
        var names = book.Fields.Select(f => f.Name).ToList();
        return names.Count == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];
    }

    private static string Describe(Type type)
    {
        var bare = Nullable.GetUnderlyingType(type) ?? type;
        return bare == typeof(string) ? "text"
            : bare == typeof(DateTime) || bare == typeof(DateOnly) ? "a date, such as \"2026-12-19\""
            : "a number";
    }
}

/// <summary>
/// A random order for each pass through a book of <paramref name="count"/> items (Q755): the same seed and pass always
/// give the same order, so a restart in the middle of a pass carries on without repeats. Keeps the latest pass's order.
/// </summary>
/// <param name="seed">The seed: <c>seed=</c>'s, or one chosen at random and kept with the pipeline's state.</param>
/// <param name="count">How many items there are.</param>
public sealed class Shuffle(long seed, long count)
{
    private long _pass = -1;
    private long[]? _order;

    /// <summary>The place in the book of the item at <paramref name="place"/> in Enumerate's own count, which runs through pass after pass.</summary>
    public long PlaceOf(long place)
    {
        var pass = Math.DivRem(place, count, out var position);
        if (position < 0)
        {
            pass--;
            position += count;
        }
        if (_order is null || pass != _pass)
        {
            _order = Order(seed, pass, count);
            _pass = pass;
        }
        return _order[position];
    }

    /// <summary>One pass's order: Fisher–Yates, driven by SplitMix64 so it's the same on every machine and .NET.</summary>
    public static long[] Order(long seed, long pass, long count)
    {
        var order = new long[count];
        for (var i = 0L; i < count; i++)
            order[i] = i;
        var state = Mix(unchecked((ulong)seed ^ Mix((ulong)pass)));
        for (var i = count - 1; i > 0; i--)
        {
            var j = (long)Math.BigMul(Next(ref state), (ulong)(i + 1), out _);
            (order[i], order[j]) = (order[j], order[i]);
        }
        return order;
    }

    private static ulong Next(ref ulong state) => Mix(state += 0x9E3779B97F4A7C15UL);

    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>Enumerate's settings that shape what it reads of a book.</summary>
/// <param name="Sort">How to order it, or null for the book's own order.</param>
/// <param name="SortBy">The field to order and bound it by, or null for the book's own.</param>
/// <param name="Countries">The countries whose items to keep, by ISO code; none keeps all.</param>
/// <param name="From">The least the field may be.</param>
/// <param name="To">The most the field may be.</param>
/// <param name="Where">A condition each item must pass.</param>
public sealed record ViewSettings(BookSort? Sort, string? SortBy, IReadOnlyCollection<string> Countries, BookBound? From, BookBound? To, ItemCondition? Where);

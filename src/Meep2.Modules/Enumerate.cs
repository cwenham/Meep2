using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Meep2.Modules.Books;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// Emits an item from a book in the library for each message it receives: a <see cref="BookItem"/>, or the book's own
/// kind of item, such as a <see cref="TarotCard"/>. In Meeplang: <c>Enumerate "Countries"</c> to step through a book in
/// order, one item for each message, or <c>Enumerate "Lorem Ipsum" index=msg.Count</c> to choose the item, or
/// <c>Enumerate "Common Passwords" all=true</c> for every item.
/// </summary>
/// <remarks>
/// <para>
/// The index counts from 0 and wraps around the end of the book, so 12 in a book of 5 items is item 2, and -1 is the
/// last. Without <c>index</c>, Enumerate keeps its own place in the book: it starts at item 0 and moves on one each
/// time, wrapping at the end (Q162). Its place is saved with the pipeline's state, so a restart carries on from it. The
/// message that asked for the item is its parent, so <c>fam</c> reaches it. To pace it, put it under an Interval.
/// </para>
/// <para>
/// <c>sort=ascending</c> or <c>descending</c> orders the book by its own field (a river's length, say) or by
/// <c>sort-by=</c>'s; <c>country=</c>, <c>from=</c>, <c>to=</c> and <c>where=</c> keep only some of its items
/// (library-expansion.md, Q716, Q717). The index and Enumerate's own place count within what's left, and changing them
/// starts its own count again from the beginning. <c>sort=shuffled</c> puts the book in a new random order for each
/// pass, so stepping draws every item once before any comes again, as cards from a deck (Q755); <c>seed=</c> gives
/// the same orders every time, and without it a seed is chosen at random and kept with the pipeline's state, so a
/// restart carries on through the same pass.
/// </para>
/// <para>
/// A book fetched from outside Meep, such as Revoked Certificates, makes items marked as a <c>Fetch</c>'s are: they
/// can't choose a file or a host unless the line's <c>@trust</c> says so (Q750).
/// </para>
/// <para>
/// A sequence, such as Primes or Moon Phases, has no end, so it never wraps and can't be sorted or filtered, only
/// started somewhere with <c>from=</c>. Fibonacci has an end, F(4,786): an <c>index</c> past it is an error, but
/// Enumerate's own count wraps back to F(0) after it (Q719). Moon Phases, counting by itself, starts at the next phase
/// after the pipeline starts.
/// </para>
/// <para>
/// With <c>all=true</c>, each message brings out the whole book, in order (Q164). Emitting never waits, so a book larger
/// than the next module's buffer would lose its first items. The loader warns about that (Q169); raise <c>buffer</c>
/// for a book that large.
/// </para>
/// <para>
/// The built-in books are in <see cref="Library"/>. Plugins add more with <see cref="LibraryBookAttribute"/>. Errors
/// are passed on untouched.
/// </para>
/// </remarks>
[Verb("Enumerate")]
[KeepsState]
[StateMerges(false)]
[Emits(typeof(BookItem))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Enumerate(EnumerateParameters parameters)
    : AInflection<Message>, IChosenByParameters<EnumerateParameters>, IEmitsAtOnce<EnumerateParameters>,
        IEmitsByParameters<EnumerateParameters>, IUntrustedByParameters<EnumerateParameters>
{
    // Its own place in the book, saved with the pipeline's state so a restart carries on from it.
    private StateValue<long>? _next;

    // With sort=shuffled, the order of each pass (Q755).
    private Shuffle? _shuffle;
    private long _seed;

    /// <summary>Takes <c>index</c> or <c>all</c>, but not both.</summary>
    public static string? WhyNot(EnumerateParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.All && parameters.Index is not null ? "takes index or all=true, not both" : null;
    }

    /// <summary>With <c>all=true</c>, the whole book, as filtered.</summary>
    public static long? MostAtOnce(EnumerateParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.All && parameters.TryGetView(out var view) ? view.Count : null;
    }

    /// <summary>The book's own kind of item.</summary>
    public static IReadOnlyList<Type>? Emitted(EnumerateParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return [parameters.Book.ItemType];
    }

    /// <summary>Whether its book is fetched from outside Meep, so its items are marked as a Fetch's are (Q750).</summary>
    public static bool BringsInOutsideText(EnumerateParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Book.FromOutside;
    }

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (parameters.Sort == BookSort.Shuffled && parameters.View.Count is { } count and > 0)
        {
            _seed = parameters.Seed ?? ChosenSeed(context);
            _shuffle = new Shuffle(_seed, count);
        }
        if (parameters.Index is null && (!parameters.All || _shuffle is not null))
            Place(context);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return ValueTask.CompletedTask;
        }

        var view = parameters.View;
        try
        {
            if (parameters.All)
            {
                if (_shuffle is null)
                {
                    foreach (var item in view.Items())
                        context.Emit(item.ToEmit());
                    return ValueTask.CompletedTask;
                }
                var pass = Place(context);
                foreach (var place in Shuffle.Order(_seed, pass.Value, view.Count!.Value))
                    context.Emit(view.ItemAt(place).ToEmit());
                pass.Value++;
                return ValueTask.CompletedTask;
            }
            var one = parameters.Index is { } chosen ? Chosen(view, chosen.Evaluate(message)) : Next(view, context);
            context.Emit(one.ToEmit());
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            context.EmitError(FirstLine(exception.Message), exception);
        }
        return ValueTask.CompletedTask;
    }

    // The item an index chooses: wrapping within a book with an end, unless the book refuses it, as Fibonacci refuses
    // one past F(4,786) (Q719); from where from= started a sequence.
    private BookItem Chosen(BookView view, long index)
    {
        if (_shuffle is not null)
            return view.ItemAt(_shuffle.PlaceOf(index));
        if (view.Count is not { } count)
            return view.Book.ItemAt(view.Book.Place(view.Start + index));
        if (count == view.Book.Count && view.Start == 0)
            return view.ItemAt(view.Book.Place(index));
        return view.ItemAt(((index % count) + count) % count);
    }

    // The next item in its own count: wrapping at the end of a book, carrying on through a sequence.
    private BookItem Next(BookView view, ModuleContext context)
    {
        var next = Place(context);
        var place = next.Value;
        next.Value = place + 1;
        if (_shuffle is not null)
            return view.ItemAt(_shuffle.PlaceOf(place));
        return view.Count is { } count
            ? view.ItemAt(((place % count) + count) % count)
            : view.Book.ItemAt(view.Book.Place(place));
    }

    // Its place, kept under a name that says how the book is filtered and sorted, so changing them starts the count
    // again (Q716). A sequence's place is the book's own, starting where from= or the sequence says.
    private StateValue<long> Place(ModuleContext context)
    {
        if (_next is { } next)
            return next;
        next = _next = context.State.Value<long>(parameters.StateName);
        var view = parameters.View;
        if (!next.HasValue && view.Count is null)
        {
            next.Value = parameters.From is null && view.Book is ISequence sequence
                ? sequence.StartPlace(DateTime.UtcNow)
                : view.Start;
        }
        return next;
    }

    // Without seed=, a seed chosen at random the first time and kept with the pipeline's state, so a restart carries
    // on through the same orders (Q755).
    private long ChosenSeed(ModuleContext context)
    {
        var seed = context.State.Value<long>(parameters.StateName + " seed");
        if (!seed.HasValue)
            seed.Value = Random.Shared.NextInt64();
        return seed.Value;
    }

    private static string FirstLine(string text)
    {
        // ArgumentOutOfRangeException adds " (Parameter 'index')" to the message it's given.
        var at = text.IndexOf(" (Parameter", StringComparison.Ordinal);
        return at < 0 ? text : text[..at];
    }
}

/// <summary>Parameters for <see cref="Enumerate"/>.</summary>
public sealed record EnumerateParameters : ICheckedParameters
{
    private BookView? _view;
    private string? _problem;

    /// <summary>The book to read from, such as <c>"Countries"</c>, or <c>"Plugin.Book"</c> for a plugin's.</summary>
    [Positional]
    public required Book Book { get; init; }

    /// <summary>
    /// Which item to emit, worked out for each message, counting from 0 and wrapping around the end. Without it, the
    /// items in order, one for each message.
    /// </summary>
    public Computed<long>? Index { get; init; }

    /// <summary>Emits every item in the book, in order, for each message, instead of one.</summary>
    public bool All { get; init; }

    /// <summary><c>ascending</c> or <c>descending</c>, by the book's own field or <c>sort-by=</c>'s. The book's own order unless set.</summary>
    public BookSort? Sort { get; init; }

    /// <summary>The field to sort and bound by, such as <c>Population</c>, instead of the book's own.</summary>
    public string? SortBy { get; init; }

    /// <summary>Only items of these countries, by ISO code: <c>country=GB</c>, or <c>country="JP, KR"</c>.</summary>
    public CountryCodes? Country { get; init; }

    /// <summary>
    /// Only items whose field (the book's own, or <c>sort-by=</c>'s) is at least this: <c>from=100</c> for rivers of
    /// 100 km or more. For a sequence, where to start, as the first prime at or above a number.
    /// </summary>
    public BookBound? From { get; init; }

    /// <summary>Only items whose field is at most this.</summary>
    public BookBound? To { get; init; }

    /// <summary>Only items this is true for, written about <c>item</c>: <c>where=item.Countries.Count &gt; 1</c>.</summary>
    public ItemCondition? Where { get; init; }

    /// <summary>With <c>sort=shuffled</c>, a number that gives the same random orders every time, as for tests. Chosen at random without it.</summary>
    public long? Seed { get; init; }

    /// <summary>What it reads of the book, filtered and sorted, worked out once when the pipeline loads.</summary>
    public BookView View => TryGetView(out var view) ? view : throw new InvalidOperationException(_problem);

    /// <summary>The name its place is kept under: changing the sort or a filter starts it again (Q716).</summary>
    internal string StateName =>
        Sort is null && SortBy is null && Country is null && From is null && To is null && Where is null
            ? "next"
            : string.Create(CultureInfo.InvariantCulture, $"next sort={Sort} by={SortBy} country={Country} from={From} to={To} where={Where?.Text}")
                + (Seed is { } seed ? string.Create(CultureInfo.InvariantCulture, $" seed={seed}") : "");

    /// <summary>The view, if the parameters fit the book.</summary>
    public bool TryGetView([NotNullWhen(true)] out BookView? view)
    {
        if (_view is null && _problem is null)
        {
            (_view, _problem) = BookView.Of(Book, new ViewSettings(Sort, SortBy, Country?.Codes ?? [], From, To, Where));
        }
        view = _view;
        return view is not null;
    }

    /// <inheritdoc/>
    public string? WhyNot()
    {
        if (!TryGetView(out _))
            return _problem;
        if (All && Book.Count is null)
            return $"can't bring out all of {Book.Name}, which has no end";
        if (Seed is not null && Sort != BookSort.Shuffled)
            return "takes seed= only with sort=shuffled";
        return null;
    }
}

/// <summary>ISO 3166 country codes, as Enumerate's <c>country=</c> takes them: <c>GB</c>, or <c>"JP, KR"</c>.</summary>
/// <param name="Codes">The codes, in upper case.</param>
public sealed record CountryCodes(IReadOnlyList<string> Codes) : IParsable<CountryCodes>
{
    /// <inheritdoc/>
    public static CountryCodes Parse(string s, IFormatProvider? provider) =>
        TryParse(s, provider, out var codes) ? codes : throw new FormatException($"country= takes ISO country codes, such as GB or \"JP, KR\", not {s}.");

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out CountryCodes result)
    {
        var codes = (s ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToUpperInvariant())
            .ToList();
        result = codes.Count > 0 && codes.All(c => c.Length is 2 or 3 && c.All(char.IsAsciiLetter)) ? new CountryCodes(codes) : null;
        return result is not null;
    }

    /// <inheritdoc/>
    public override string ToString() => string.Join(",", Codes);
}

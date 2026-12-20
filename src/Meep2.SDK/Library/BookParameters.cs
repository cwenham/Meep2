using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Meep2.SDK.Library;

/// <summary>
/// A bound on a book's items, as Enumerate's <c>from=</c> and <c>to=</c> take one (library-expansion.md, Q717): a
/// number, such as <c>from=100</c> for rivers of 100 km or more, or a time, such as <c>from="2026-12-19"</c>. It's
/// kept as it was written, and read as the field it bounds when the book is known.
/// </summary>
/// <param name="Text">The bound as written.</param>
public sealed record BookBound(string Text) : IParsable<BookBound>
{
    /// <summary>The bound as a number, if it's one.</summary>
    public decimal? Number => decimal.TryParse(Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The bound as a value of <paramref name="type"/>, a field's type, or null if it can't be one.</summary>
    public object? As(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var bare = Nullable.GetUnderlyingType(type) ?? type;
        var invariant = CultureInfo.InvariantCulture;
        if (bare == typeof(string))
            return Text;
        if (bare == typeof(DateTime))
            return DateTime.TryParse(Text, invariant, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        if (bare == typeof(DateOnly))
            return DateOnly.TryParse(Text, invariant, out var date) ? date : null;
        if (Number is not { } number)
            return null;
        try
        {
            return bare == typeof(Numbers.BigDecimal) ? (Numbers.BigDecimal)number : Convert.ChangeType(number, bare, invariant);
        }
        catch (Exception exception) when (exception is InvalidCastException or OverflowException or FormatException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public static BookBound Parse(string s, IFormatProvider? provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(s);
        return new BookBound(s.Trim());
    }

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out BookBound result)
    {
        result = string.IsNullOrWhiteSpace(s) ? null : new BookBound(s.Trim());
        return result is not null;
    }

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>
/// A condition on each item of a book, as Enumerate's <c>where=</c> takes one, written about <c>item</c>, as in
/// <c>where=item.Length &gt;= 500</c>, and checked against the book's item type when the pipeline loads (Q717).
/// </summary>
/// <param name="Text">The condition as written.</param>
/// <param name="Test">Whether an item passes.</param>
public sealed record ItemCondition(string Text, Func<BookItem, bool> Test);

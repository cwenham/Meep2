using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.SDK.Library;

/// <summary>
/// An item from a book in the library, as <c>Enumerate</c> emits it and <c>library["Book"][key]</c> gives it. A book
/// whose items have fields of their own, such as a river's length, derives a record from this one with them as public
/// properties (library-expansion.md, Q714), so <c>msg.Length</c> is checked when the pipeline loads.
/// </summary>
/// <remarks>
/// A book keeps one of each item, with its <see cref="Book"/> and <see cref="Index"/> set. Enumerate emits a copy made
/// with <see cref="ToEmit"/>, a new message each time.
/// </remarks>
[Table("BookItems")]
public record BookItem : Message, IHasText
{
    /// <summary>An item with no text yet, for a derived record to fill in.</summary>
    protected BookItem()
    {
    }

    /// <summary>An item of plain text.</summary>
    /// <param name="book">The book's name, as the library spells it.</param>
    /// <param name="index">The item's place in the book, counting from 0.</param>
    /// <param name="text">The item.</param>
    public BookItem(string book, long index, string text)
    {
        Book = book;
        Index = index;
        Text = text;
    }

    /// <summary>The book's name, as the library spells it.</summary>
    [Indexed]
    public string Book { get; init; } = "";

    /// <summary>
    /// The item's place in the book, counting from 0: in the book's own order, before any sort or filter. For a moon
    /// phase, it can be below 0.
    /// </summary>
    public long Index { get; init; }

    /// <summary>The item as text, such as a country's or a river's name.</summary>
    public string Text { get; init; } = "";

    /// <summary>A copy to emit: a new message with no parents, so the runtime makes it a child of the one handled.</summary>
    public BookItem ToEmit() => this with { Parents = default };
}

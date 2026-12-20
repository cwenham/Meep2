using System.Collections.Concurrent;
using System.Reflection;

namespace Meep2.SDK.Library;

/// <summary>
/// A book in the library: a list of items for <c>Enumerate</c> and for lookups in expressions, as in
/// <c>library["ISO 3166"]["GB"]</c> (library-expansion.md). Bundled books, books read from the machine (such as its
/// root certificates) and generated sequences (such as the primes) are all books.
/// </summary>
/// <remarks>
/// Derive from <see cref="Book{T}"/>, which gives a book its typed indexes. A plugin that has its items in memory can
/// use <see cref="ListBook{T}"/>, or mark a list with <c>[LibraryBook]</c> and let the library make one.
/// </remarks>
public abstract class Book
{
    private IReadOnlyList<BookField>? _fields;

    /// <summary>A book of items of <paramref name="itemType"/>.</summary>
    protected Book(string name, Type itemType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(itemType);
        if (!typeof(BookItem).IsAssignableFrom(itemType))
            throw new ArgumentException($"A book's items must be BookItems, and {itemType.Name} isn't one.", nameof(itemType));
        Name = name;
        ItemType = itemType;
    }

    /// <summary>The book's name, as the library spells it, such as <c>Countries</c>.</summary>
    public string Name { get; }

    /// <summary>The type of its items: <see cref="BookItem"/>, or a record derived from it.</summary>
    public Type ItemType { get; }

    /// <summary>How many items it has, or null for a sequence without end, such as the primes.</summary>
    public abstract long? Count { get; }

    /// <summary>
    /// Whether <c>Enumerate</c>, keeping its own count, goes back to the first item after the last. Every book with an
    /// end does, Fibonacci included (Q719); a sequence without end never gets there.
    /// </summary>
    public bool Wraps => Count is not null;

    /// <summary>
    /// The fields <c>[key]</c> looks an item up by, in order, before its <see cref="BookItem.Text"/>: <c>Code</c> for
    /// ISO 3166, so <c>["GB"]</c> finds the United Kingdom. Keys are matched ignoring case.
    /// </summary>
    public virtual IReadOnlyList<string> KeyFields => [];

    /// <summary>
    /// The field the book's own order follows, which <c>sort=</c>, <c>from=</c> and <c>to=</c> use unless
    /// <c>sort-by=</c> says otherwise: <c>Length</c> for rivers. Null when the book is in an order of its own, such as
    /// a deck's or a book of plain text; then they use <see cref="BookItem.Text"/>.
    /// </summary>
    public virtual string? OrderField => null;

    /// <summary>Whether the book's own order is from the largest <see cref="OrderField"/> down, as rivers are, longest first.</summary>
    public virtual bool OrderDescending => false;

    /// <summary>
    /// Whether its items come from outside Meep, fetched from a list someone else publishes, as Revoked Certificates'
    /// are. Then they're marked as a <c>Fetch</c>'s are (<see cref="Modules.UntrustedAttribute"/>): they can trigger
    /// what the pipeline wrote in full, but can't choose a file or a host unless the line's <c>@trust</c> says so
    /// (library-expansion.md, Q750). Bundled books and what Meep reads of the machine itself aren't.
    /// </summary>
    public virtual bool FromOutside => false;

    /// <summary>
    /// What it couldn't read, as sentences, such as a list it couldn't fetch and has no copy of: warned about when a
    /// pipeline that names it loads. Reading it reads the book.
    /// </summary>
    public virtual IReadOnlyList<string> Problems => [];

    /// <summary>The fields of its items, for <c>sort-by=</c>, <c>from=</c> and <c>to=</c>: <c>Text</c>, <c>Index</c> and the item type's own.</summary>
    public IReadOnlyList<BookField> Fields => _fields ??= BookField.Of(ItemType);

    /// <summary>A field by name, ignoring case, or null.</summary>
    public BookField? Field(string name) => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The place an index names: for a book with an end, counted from 0 and wrapping both ways, so -1 is the last item.
    /// A sequence may refuse an index, as Fibonacci refuses one past its end, with an <see cref="ArgumentOutOfRangeException"/>
    /// whose message says why.
    /// </summary>
    public virtual long Place(long index)
    {
        if (Count is not { } count)
            return index;
        if (count == 0)
            throw new ArgumentOutOfRangeException(nameof(index), $"The book {Name} is empty.");
        return ((index % count) + count) % count;
    }

    /// <summary>The item at a place <see cref="Place"/> gave.</summary>
    public abstract BookItem ItemAt(long place);

    /// <summary>The items in the book's own order, from a place on: to the end, or without end for a sequence.</summary>
    public virtual IEnumerable<BookItem> ItemsFrom(long place)
    {
        for (var i = place; Count is not { } count || i < count; i++)
            yield return ItemAt(i);
    }

    /// <summary>The first item in the book's order whose key (see <see cref="KeyFields"/>) is <paramref name="key"/>, or null.</summary>
    public BookItem? FindItem(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Keys().TryGetValue(key, out var places) ? ItemAt(places[0]) : null;
    }

    /// <summary>Every item whose key is <paramref name="key"/>, in the book's order.</summary>
    public IReadOnlyList<BookItem> FindAllItems(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Keys().TryGetValue(key, out var places) ? [.. places.Select(ItemAt)] : [];
    }

    /// <summary>
    /// The places of the items under each key. A book with an end reads every item once to make it; a book that keeps
    /// its items compressed holds it for a while, then lets it go.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, long[]> Keys()
    {
        if (Count is null)
            throw new NotSupportedException($"{Name} has no end, so it can't be looked up by name.");
        return MakeKeys(ItemsFrom(0));
    }

    /// <summary>Makes the places of the items under each key, from every item in the book's order.</summary>
    protected IReadOnlyDictionary<string, long[]> MakeKeys(IEnumerable<BookItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var fields = KeyFields.Select(name => Field(name) ?? throw new InvalidOperationException($"{Name} is looked up by {name}, which its items don't have.")).ToList();
        var keys = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            foreach (var field in fields)
                Add(field.Get(item));
            Add(item.Text);

            void Add(object? value)
            {
                if (value is null || Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) is not { Length: > 0 } key)
                    return;
                if (!keys.TryGetValue(key, out var places))
                    keys[key] = places = [];
                if (places.Count == 0 || places[^1] != item.Index)
                    places.Add(item.Index);
            }
        }
        return keys.ToDictionary(k => k.Key, k => k.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>A book of items of <typeparamref name="T"/>, with the indexes and methods expressions use on it.</summary>
/// <typeparam name="T">Its items' type.</typeparam>
public abstract class Book<T> : Book
    where T : BookItem
{
    /// <summary>A book called <paramref name="name"/>.</summary>
    protected Book(string name)
        : base(name, typeof(T))
    {
    }

    /// <summary>The item at a place, counting from 0 and wrapping both ways, as <c>Enumerate</c>'s <c>index=</c> does.</summary>
    public T this[long index] => (T)ItemAt(Place(index));

    /// <summary>The first item with this key, failing if there's none. <see cref="Find"/> gives null instead.</summary>
    public T this[string key] => Find(key) ?? throw new KeyNotFoundException($"There's nothing called {key} in {Name}.");

    /// <summary>The first item with this key, or null.</summary>
    public T? Find(string key) => (T?)FindItem(key);

    /// <summary>Every item with this key, in the book's order, such as both rivers called Colorado.</summary>
    public IReadOnlyList<T> FindAll(string key) => [.. FindAllItems(key).Cast<T>()];

    /// <summary>Whether an item has this key.</summary>
    public virtual bool Contains(string key) => FindItem(key) is not null;
}

/// <summary>A book whose items are all in memory, as a plugin's usually are.</summary>
/// <typeparam name="T">Its items' type.</typeparam>
public sealed class ListBook<T> : Book<T>
    where T : BookItem
{
    private readonly T[] _items;
    private IReadOnlyDictionary<string, long[]>? _keys;

    /// <summary>
    /// A book of these items, in this order. Each is given the book's name and its place. Say it's
    /// <paramref name="fromOutside"/> when the items were fetched from a list someone else publishes.
    /// </summary>
    public ListBook(string name, IEnumerable<T> items, IReadOnlyList<string>? keyFields = null, string? orderField = null, bool orderDescending = false, bool fromOutside = false)
        : base(name)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = [.. items.Select((item, i) => (T)((BookItem)item with { Book = name, Index = i, Parents = default }))];
        KeyFields = keyFields ?? [];
        OrderField = orderField;
        OrderDescending = orderDescending;
        FromOutside = fromOutside;
    }

    /// <inheritdoc/>
    public override long? Count => _items.Length;

    /// <inheritdoc/>
    public override IReadOnlyList<string> KeyFields { get; }

    /// <inheritdoc/>
    public override string? OrderField { get; }

    /// <inheritdoc/>
    public override bool OrderDescending { get; }

    /// <inheritdoc/>
    public override bool FromOutside { get; }

    /// <inheritdoc/>
    public override BookItem ItemAt(long place) => _items[place];

    /// <inheritdoc/>
    protected override IReadOnlyDictionary<string, long[]> Keys() => _keys ??= MakeKeys(_items);
}

/// <summary>Books of plain text.</summary>
public static class ListBook
{
    /// <summary>A book of plain text, one item to each entry.</summary>
    public static ListBook<BookItem> Of(string name, IEnumerable<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new ListBook<BookItem>(name, items.Select(text => new BookItem(name, 0, text)));
    }
}

/// <summary>A field of a book's items, by which they can be sorted, bounded and filtered.</summary>
/// <param name="Name">Its name, as a pipeline writes it: <c>Length</c>.</param>
/// <param name="Type">Its type.</param>
/// <param name="Property">The property it's read from.</param>
public sealed record BookField(string Name, Type Type, PropertyInfo Property)
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<BookField>> s_fields = new();

    /// <summary>The field's value on an item.</summary>
    public object? Get(BookItem item) => Property.GetValue(item);

    /// <summary>Whether values of the field can be put in order, so it can be sorted by and bounded.</summary>
    public bool IsOrdered => typeof(IComparable).IsAssignableFrom(Nullable.GetUnderlyingType(Type) ?? Type);

    /// <summary><c>Text</c>, <c>Index</c> and the public properties an item type adds to <see cref="BookItem"/>.</summary>
    public static IReadOnlyList<BookField> Of(Type itemType) => s_fields.GetOrAdd(itemType, static type =>
    {
        var own = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead
                && (p.DeclaringType is { } declaring && declaring != typeof(BookItem) && typeof(BookItem).IsAssignableFrom(declaring)))
            .Select(p => new BookField(p.Name, p.PropertyType, p));
        return [
            new BookField(nameof(BookItem.Text), typeof(string), typeof(BookItem).GetProperty(nameof(BookItem.Text))!),
            new BookField(nameof(BookItem.Index), typeof(long), typeof(BookItem).GetProperty(nameof(BookItem.Index))!),
            .. own,
        ];
    });
}

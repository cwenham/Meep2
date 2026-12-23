using System.Reflection;
using Meep2.Codec.Books;
using Meep2.SDK.Library;

namespace Meep2.Modules.Books;

/// <summary>
/// A book kept compressed in a <c>.book</c> file (library-expansion.md, Q729), read a block at a time through the
/// <see cref="LibraryPool"/>, so stepping through it or looking up an item decompresses one block, not the book.
/// </summary>
/// <typeparam name="T">Its items' type, whose settable properties are filled from the fields of the same names.</typeparam>
public sealed class PackedBook<T> : Book<T>
    where T : BookItem
{
    private static readonly PropertyInfo s_book = typeof(BookItem).GetProperty(nameof(BookItem.Book))!;
    private static readonly PropertyInfo s_index = typeof(BookItem).GetProperty(nameof(BookItem.Index))!;
    private static readonly PropertyInfo s_text = typeof(BookItem).GetProperty(nameof(BookItem.Text))!;
    private readonly BookFile _file;
    private readonly LibraryPool _pool;
    private readonly Func<object?[], long, T> _make;

    /// <summary>The book in a <c>.book</c> file.</summary>
    /// <param name="file">The file, opened.</param>
    /// <param name="pool">Where its blocks are kept while they're in use.</param>
    public PackedBook(BookFile file, LibraryPool pool)
        : base(file?.Header.Name ?? throw new ArgumentNullException(nameof(file)))
    {
        ArgumentNullException.ThrowIfNull(pool);
        _file = file;
        _pool = pool;
        _make = ItemMaker(file.Header);
    }

    /// <summary>The book in an embedded resource of this assembly, such as <c>Meep2.Modules.Library.Rivers.book</c>.</summary>
    public static PackedBook<T> Embedded(string resource, LibraryPool? pool = null)
    {
        var assembly = typeof(PackedBook<T>).Assembly;
        Stream Open() => assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The book {resource} is missing from {assembly.GetName().Name}.");
        return new PackedBook<T>(BookFile.Open(Open), pool ?? LibraryPool.Shared);
    }

    /// <summary>Where its items came from, and their licence.</summary>
    public string? Source => _file.Header.Source;

    /// <inheritdoc/>
    public override long? Count => _file.Header.Count;

    /// <inheritdoc/>
    public override IReadOnlyList<string> KeyFields => _file.Header.KeyFields;

    /// <inheritdoc/>
    public override string? OrderField => _file.Header.OrderField;

    /// <inheritdoc/>
    public override bool OrderDescending => _file.Header.OrderDescending;

    /// <inheritdoc/>
    public override BookItem ItemAt(long place)
    {
        var block = _file.BlockOf(place);
        return Block(block)[place - _file.Blocks[block].FirstItem];
    }

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place)
    {
        if (place >= _file.Header.Count)
            yield break;
        for (var b = _file.BlockOf(place); b < _file.Blocks.Count; b++)
        {
            var items = Block(b);
            for (var i = b == _file.BlockOf(place) ? (int)(place - _file.Blocks[b].FirstItem) : 0; i < items.Length; i++)
                yield return items[i];
        }
    }

    /// <inheritdoc/>
    protected override IReadOnlyDictionary<string, long[]> Keys() =>
        _pool.Get(new PoolKey(this, "keys"), () =>
        {
            var keys = MakeKeys(ItemsFrom(0));
            return (keys, keys.Sum(k => (k.Key.Length * 2) + (k.Value.Length * 8) + 64));
        });

    /// <summary>
    /// Something worked out from the whole book, such as a sorted view, held in the pool with the book's blocks under
    /// <paramref name="what"/>.
    /// </summary>
    public TValue Pooled<TValue>(string what, Func<(TValue Value, long Bytes)> make)
        where TValue : class => _pool.Get(new PoolKey(this, what), make);

    private T[] Block(int block) =>
        _pool.Get(new PoolKey(this, block), () =>
        {
            var rows = _file.ReadBlock(block);
            var first = _file.Blocks[block].FirstItem;
            var items = new T[rows.Length];
            for (var i = 0; i < rows.Length; i++)
                items[i] = _make(rows[i], first + i);
            // Items as objects take about three times what they took as bytes.
            return (items, (_file.Blocks[block].Bytes * 3L) + (rows.Length * 64L));
        });

    // Makes an item from its fields: the text field as its Text, and each other field into the settable property of
    // the same name, if T has one.
    private Func<object?[], long, T> ItemMaker(BookHeader header)
    {
        var name = header.Name;
        var text = header.Fields.Select((f, i) => (f, i)).First(f => f.f.Name == header.TextField).i;
        var setters = header.Fields
            .Select((field, i) => (Property: typeof(T).GetProperty(field.Name, BindingFlags.Public | BindingFlags.Instance), Index: i))
            .Where(s => s.Property is { CanWrite: true } && s.Property.DeclaringType != typeof(BookItem))
            .Select(s => (Property: s.Property!, s.Index))
            .ToArray();
        foreach (var (property, index) in setters)
        {
            var kind = header.Fields[index].Kind;
            if (!Fits(property.PropertyType, kind))
                throw new InvalidOperationException($"{name}'s field {property.Name} is a {kind}, which {typeof(T).Name}.{property.Name} can't hold.");
        }
        return (row, index) =>
        {
            var item = typeof(T) == typeof(BookItem)
                ? (T)new BookItem(name, index, (string?)row[text] ?? "")
                : (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
            if (typeof(T) != typeof(BookItem))
            {
                s_book.SetValue(item, name);
                s_index.SetValue(item, index);
                s_text.SetValue(item, (string?)row[text] ?? "");
                foreach (var (property, field) in setters)
                    property.SetValue(item, Converted(row[field], property.PropertyType));
            }
            return item;
        };
    }

    private static bool Fits(Type type, BookFieldKind kind)
    {
        var bare = Nullable.GetUnderlyingType(type) ?? type;
        return kind switch
        {
            BookFieldKind.Text => bare == typeof(string),
            BookFieldKind.Integer => bare == typeof(long) || bare == typeof(int) || bare == typeof(double) || bare == typeof(decimal),
            BookFieldKind.Number => bare == typeof(double) || bare == typeof(decimal),
            BookFieldKind.Date => bare == typeof(DateOnly) || bare == typeof(DateTime),
            BookFieldKind.TextList => bare.IsAssignableFrom(typeof(string[])),
            BookFieldKind.Boolean => bare == typeof(bool),
            _ => false,
        };
    }

    private static object? Converted(object? value, Type type)
    {
        var bare = Nullable.GetUnderlyingType(type) ?? type;
        return value switch
        {
            null when bare.IsAssignableFrom(typeof(string[])) => Array.Empty<string>(),
            null => null,
            long number when bare == typeof(int) => (int)number,
            long number when bare == typeof(double) => (double)number,
            long number when bare == typeof(decimal) => (decimal)number,
            double number when bare == typeof(decimal) => (decimal)number,
            DateOnly date when bare == typeof(DateTime) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            _ => value,
        };
    }

    private sealed record PoolKey(object Book, object Part);
}

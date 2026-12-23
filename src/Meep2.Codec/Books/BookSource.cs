using System.Globalization;

namespace Meep2.Codec.Books;

/// <summary>
/// A book as it's kept in the repository, before it's packed into a <c>.book</c> file: tab-separated text, so a change
/// to it reads well in a diff (library-expansion.md, Q729).
/// </summary>
/// <remarks>
/// <para>Lines starting <c>#</c> at the top say what the book is, as <c># name: Rivers</c>:</para>
/// <list type="bullet">
/// <item><c>name</c>: the book's name (required);</item>
/// <item><c>text</c>: the field that is each item's text (the first field if not given);</item>
/// <item><c>keys</c>: the fields it's looked up by, separated by commas;</item>
/// <item><c>order</c>: the field the items are in order of, followed by <c>descending</c> if from the largest down;</item>
/// <item><c>source</c>: where the items came from, and their licence.</item>
/// </list>
/// <para>
/// The first other line names the fields, each as <c>Name:kind</c>, where the kind is <c>text</c>, <c>integer</c>,
/// <c>number</c>, <c>date</c> (as <c>2026-12-19</c>), <c>list</c> (text separated by <c>|</c>) or <c>boolean</c>. Each
/// line after it is an item, its fields separated by tabs; an empty field is null. Blank lines are passed by.
/// </para>
/// </remarks>
public static class BookSource
{
    /// <summary>Reads a book's source.</summary>
    /// <exception cref="FormatException">It isn't laid out as a book's source should be; the message says where.</exception>
    public static (BookHeader Header, List<object?[]> Rows) Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<BookFileField>? fields = null;
        var rows = new List<object?[]>();
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (line.Length == 0)
                continue;
            if (fields is null && line.StartsWith('#'))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon < 0)
                    throw new FormatException($"Line {number} should be '# setting: value'.");
                settings[line[1..colon].Trim()] = line[(colon + 1)..].Trim();
                continue;
            }
            var cells = line.Split('\t');
            if (fields is null)
            {
                fields = [.. cells.Select(cell => Field(cell, number))];
                continue;
            }
            if (cells.Length > fields.Count)
                throw new FormatException($"Line {number} has {cells.Length} fields, more than the {fields.Count} named.");
            var row = new object?[fields.Count];
            for (var f = 0; f < cells.Length; f++)
                row[f] = cells[f].Length == 0 ? null : Value(cells[f], fields[f], number);
            rows.Add(row);
        }
        if (fields is null)
            throw new FormatException("There's no line naming the fields.");
        if (!settings.TryGetValue("name", out var name) || name.Length == 0)
            throw new FormatException("There's no '# name:' line.");
        var text = settings.GetValueOrDefault("text") ?? fields[0].Name;
        if (!fields.Any(f => f.Name == text && f.Kind == BookFieldKind.Text))
            throw new FormatException($"The text field {text} isn't one of the text fields named.");
        string? orderField = null;
        var descending = false;
        if (settings.TryGetValue("order", out var order))
        {
            var words = order.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            orderField = words[0];
            descending = words.Length > 1 && words[1].Equals("descending", StringComparison.OrdinalIgnoreCase);
        }
        var keys = settings.TryGetValue("keys", out var keyText)
            ? keyText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        foreach (var named in keys.Append(orderField).OfType<string>())
        {
            if (!fields.Any(f => f.Name == named))
                throw new FormatException($"{named} is named in a setting but isn't one of the fields.");
        }
        var header = new BookHeader
        {
            Name = name,
            Fields = fields,
            TextField = text,
            KeyFields = keys,
            OrderField = orderField,
            OrderDescending = descending,
            Source = settings.GetValueOrDefault("source"),
            Count = rows.Count,
        };
        return (header, rows);
    }

    private static BookFileField Field(string cell, int line)
    {
        var colon = cell.IndexOf(':', StringComparison.Ordinal);
        var kind = colon < 0 ? "text" : cell[(colon + 1)..];
        var name = colon < 0 ? cell : cell[..colon];
        return new BookFileField(name, kind.ToLowerInvariant() switch
        {
            "text" => BookFieldKind.Text,
            "integer" => BookFieldKind.Integer,
            "number" => BookFieldKind.Number,
            "date" => BookFieldKind.Date,
            "list" => BookFieldKind.TextList,
            "boolean" => BookFieldKind.Boolean,
            _ => throw new FormatException($"Line {line} names {name} as a {kind}, which isn't a kind of field."),
        });
    }

    private static object Value(string cell, BookFileField field, int line)
    {
        try
        {
            return field.Kind switch
            {
                BookFieldKind.Text => cell,
                BookFieldKind.Integer => long.Parse(cell, NumberStyles.Integer, CultureInfo.InvariantCulture),
                BookFieldKind.Number => double.Parse(cell, NumberStyles.Float, CultureInfo.InvariantCulture),
                BookFieldKind.Date => DateOnly.ParseExact(cell, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                BookFieldKind.TextList => cell.Split('|'),
                BookFieldKind.Boolean => bool.Parse(cell),
                _ => throw new FormatException(),
            };
        }
        catch (FormatException)
        {
            throw new FormatException($"Line {line}: {field.Name} should be a {field.Kind}, and '{cell}' isn't one.");
        }
    }
}

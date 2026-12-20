using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;
using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

// What Extract's inflections emit, one type for each way of reading text (extract.md, Q656). Each refers to the text
// it came from where it can, rather than copying it (Q665): the parent message holds that text anyway.

/// <summary>A piece of a text between separators, as <c>Extract split=</c> emits it.</summary>
[Table("TextParts")]
public sealed record TextPart : Message, IHasTextMemory
{
    private readonly ReadOnlyMemory<char> _memory;
    private string? _text;

    /// <summary>Makes one from its text, as a recording does.</summary>
    /// <param name="text">The piece.</param>
    /// <param name="index">Its place among the pieces of its text, counting from 0.</param>
    public TextPart(string text, long index)
    {
        ArgumentNullException.ThrowIfNull(text);
        _text = text;
        _memory = text.AsMemory();
        Index = index;
    }

    private TextPart(ReadOnlyMemory<char> memory, long index)
    {
        _memory = memory;
        Index = index;
    }

    /// <summary>Makes one that refers to part of a larger text, without copying it.</summary>
    public static TextPart Of(ReadOnlyMemory<char> text, long index) => new(text, index);

    /// <summary>The piece, without its separator.</summary>
    public string Text => _text ??= _memory.ToString();

    /// <summary>Its place among the pieces of its text, counting from 0.</summary>
    public long Index { get; }

    ReadOnlyMemory<char> IHasTextMemory.TextMemory => _memory;
}

/// <summary>
/// A match of a regular expression, as <c>Extract regex=</c> emits it. Its groups are read by name, as
/// <c>msg.level</c>, ignoring case, and by number, as <c>msg[1]</c>, where <c>msg[0]</c> is the whole match. A group that
/// didn't take part is null. The match's own members come before a group of the same name; <c>msg["Text"]</c> reaches
/// the group (Q659).
/// </summary>
[Table("RegexMatches")]
public sealed record RegexMatch : Message, IHasTextMemory, IHasDynamicMembers, IHasDynamicElements, IRecordable<RegexMatch>
{
    private readonly Match? _match;
    private readonly ReadOnlyMemory<char> _memory;
    private readonly RegexGroupNames _names;
    private string?[]? _values;
    private string? _text;

    /// <summary>Makes one from a match in the string it searched.</summary>
    /// <param name="searched">The string the expression searched, which the match is part of.</param>
    /// <param name="match">The match.</param>
    /// <param name="names">The names of the expression's groups, by number.</param>
    /// <param name="index">Its place among the matches in its text, counting from 0.</param>
    /// <param name="start">Where in <paramref name="searched"/> the text Extract read starts, so <see cref="Position"/> counts from there.</param>
    public RegexMatch(string searched, Match match, RegexGroupNames names, long index, int start)
    {
        ArgumentNullException.ThrowIfNull(searched);
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(names);
        _match = match;
        _memory = searched.AsMemory(match.Index, match.Length);
        _names = names;
        Index = index;
        Position = match.Index - start;
    }

    private RegexMatch(string?[] values, RegexGroupNames names, long index, int position)
    {
        _values = values;
        _names = names;
        _text = values.Length > 0 ? values[0] ?? "" : "";
        _memory = _text.AsMemory();
        Index = index;
        Position = position;
    }

    /// <summary>The whole match.</summary>
    public string Text => _text ??= _memory.ToString();

    /// <summary>Its place among the matches in its text, counting from 0.</summary>
    public long Index { get; }

    /// <summary>Where the match starts in the text, counting characters from 0.</summary>
    public int Position { get; }

    /// <summary>How many groups the expression has, counting the whole match as group 0.</summary>
    public int Count => _names.Count;

    ReadOnlyMemory<char> IHasTextMemory.TextMemory => _memory;

    /// <summary>A group by name, ignoring case; or, when there's no group of that name, one of the match's own members.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        if (_names.NumberOf(name) is { } number)
        {
            value = Group(number);
            return true;
        }
        return OwnMember(name, out value);
    }

    IEnumerable<string> IHasDynamicMembers.MemberNames => _names.Named;

    /// <summary>A group by number: 0 is the whole match.</summary>
    public bool TryGetElement(int position, out object? value)
    {
        value = position >= 0 && position < _names.Count ? Group(position) : null;
        return position >= 0 && position < _names.Count;
    }

    private string? Group(int number)
    {
        var values = _values ??= new string?[_names.Count];
        if (values[number] is null && _match is { } match && match.Groups[number] is { Success: true } group)
            values[number] = group.Value;
        return values[number];
    }

    private bool OwnMember(string name, out object? value)
    {
        value = name.ToUpperInvariant() switch
        {
            "TEXT" => Text,
            "INDEX" => Index,
            "POSITION" => Position,
            "COUNT" => Count,
            _ => null,
        };
        return value is not null;
    }

    static void IRecordable<RegexMatch>.Write(RegexMatch message, RecordWriter writer)
    {
        writer.Write("Index", message.Index);
        writer.Write("Position", message.Position);
        writer.Write("Groups", Enumerable.Range(0, message._names.Count).Select(message.Group).ToList());
        writer.Write("Names", message._names.ByNumber.ToList());
    }

    static RegexMatch IRecordable<RegexMatch>.Read(RecordReader reader)
    {
        var groups = reader.Read<List<string?>>("Groups") ?? throw new FormatException("A regular expression's match needs its groups.");
        var names = reader.Read<List<string?>>("Names") ?? [.. groups.Select(_ => (string?)null)];
        if (names.Count != groups.Count)
            throw new FormatException("A regular expression's match has a different number of groups and names.");
        return new RegexMatch([.. groups], new RegexGroupNames(names), reader.Read<long>("Index"), reader.Read<int>("Position"));
    }

    /// <summary>Prints the match and its named groups.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Text = ").Append(Text).Append(", Index = ").Append(Index).Append(", Position = ").Append(Position);
        foreach (var name in _names.Named)
            builder.Append(", ").Append(name).Append(" = ").Append(Group(_names.NumberOf(name)!.Value));
        return true;
    }
}

/// <summary>The names of a regular expression's groups, by number, worked out once for each expression.</summary>
public sealed class RegexGroupNames
{
    private readonly Dictionary<string, int> _numbers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads them from an expression: a group without a name of its own has none.</summary>
    public RegexGroupNames(Regex regex)
        : this(Names(regex))
    {
    }

    /// <summary>Makes them from names by number, null for a group without a name.</summary>
    public RegexGroupNames(IReadOnlyList<string?> byNumber)
    {
        ArgumentNullException.ThrowIfNull(byNumber);
        ByNumber = byNumber;
        for (var number = 0; number < byNumber.Count; number++)
        {
            if (byNumber[number] is { } name)
                _numbers.TryAdd(name, number); // two that differ only in case: the first
        }
    }

    /// <summary>Each group's name, by number, or null for one without a name.</summary>
    public IReadOnlyList<string?> ByNumber { get; }

    /// <summary>How many groups there are, the whole match included.</summary>
    public int Count => ByNumber.Count;

    /// <summary>The names, in order.</summary>
    public IEnumerable<string> Named => ByNumber.OfType<string>();

    /// <summary>The number of the group with a name, ignoring case, or null if there's none.</summary>
    public int? NumberOf(string name) => _numbers.TryGetValue(name, out var number) ? number : null;

    private static string?[] Names(Regex regex)
    {
        ArgumentNullException.ThrowIfNull(regex);
        var numbers = regex.GetGroupNumbers();
        var names = new string?[numbers.Length == 0 ? 0 : numbers.Max() + 1];
        foreach (var number in numbers)
        {
            var name = regex.GroupNameFromNumber(number);
            names[number] = name.All(char.IsAsciiDigit) ? null : name;
        }
        return names;
    }
}

/// <summary>
/// A row of CSV, as <c>Extract csv=</c> emits it. Its fields are read by the header's names, as <c>msg.Zone</c> or
/// <c>msg["Station code"]</c>, ignoring case, and by position, as <c>msg[0]</c>. Every field is text (Q662). A field the
/// header names but the row is too short to have is null. A column comes before the row's own member of the same name,
/// so a column called <c>Id</c> or <c>Text</c> is what <c>msg.Id</c> or <c>msg.Text</c> reads (sql.md, Q768, which
/// changed Q659 for CSV); the row's whole text is still <c>{msg}</c>.
/// </summary>
[Table("CsvRows")]
[DynamicMembersFirst]
public sealed record CsvRow : Message, IHasTextMemory, IHasDynamicMembers, IHasDynamicElements, IRecordable<CsvRow>
{
    private readonly ReadOnlyMemory<char> _memory;
    private readonly ReadOnlyMemory<char>[] _fields;
    private readonly CsvColumns _columns;
    private string?[]? _values;
    private string? _text;

    /// <summary>Makes one from the fields it was read as.</summary>
    /// <param name="text">The row as written, without its line end.</param>
    /// <param name="fields">Its fields, with their quotes taken off.</param>
    /// <param name="columns">The header's names, or none without a header.</param>
    /// <param name="index">The row's number, counting from 0 and not counting the header.</param>
    public CsvRow(ReadOnlyMemory<char> text, ReadOnlyMemory<char>[] fields, CsvColumns columns, long index)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(columns);
        _memory = text;
        _fields = fields;
        _columns = columns;
        Index = index;
    }

    /// <summary>The row as written, without its line end.</summary>
    public string Text => _text ??= _memory.ToString();

    /// <summary>The row's number, counting from 0 and not counting the header.</summary>
    public long Index { get; }

    /// <summary>How many fields the row has.</summary>
    public int Count => _fields.Length;

    ReadOnlyMemory<char> IHasTextMemory.TextMemory => _memory;

    /// <summary>A field by the header's name for it, ignoring case; or, when there's no column of that name, one of the row's own members.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        if (_columns.PositionOf(name) is { } position)
        {
            value = position < _fields.Length ? Field(position) : null;
            return true;
        }
        value = name.ToUpperInvariant() switch
        {
            "TEXT" => Text,
            "INDEX" => Index,
            "COUNT" => Count,
            _ => null,
        };
        return value is not null;
    }

    IEnumerable<string> IHasDynamicMembers.MemberNames => _columns.Named;

    /// <summary>A field by position, counting from 0.</summary>
    public bool TryGetElement(int position, out object? value)
    {
        var there = position >= 0 && position < _fields.Length;
        value = there ? Field(position) : null;
        return there;
    }

    private string Field(int position)
    {
        var values = _values ??= new string?[_fields.Length];
        return values[position] ??= _fields[position].ToString();
    }

    static void IRecordable<CsvRow>.Write(CsvRow message, RecordWriter writer)
    {
        writer.Write("Text", message.Text);
        writer.Write("Index", message.Index);
        writer.Write("Fields", Enumerable.Range(0, message._fields.Length).Select(message.Field).ToList());
        writer.Write("Columns", message._columns.ByPosition.ToList());
    }

    static CsvRow IRecordable<CsvRow>.Read(RecordReader reader)
    {
        var fields = reader.Read<List<string>>("Fields") ?? throw new FormatException("A CSV row needs its fields.");
        var columns = reader.Read<List<string?>>("Columns") ?? [];
        return new CsvRow(
            (reader.Read<string>("Text") ?? "").AsMemory(),
            [.. fields.Select(f => (f ?? "").AsMemory())],
            new CsvColumns(columns),
            reader.Read<long>("Index"));
    }

    /// <summary>Prints the row's fields, by name where the header gives one.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Index = ").Append(Index);
        for (var i = 0; i < _fields.Length; i++)
        {
            var name = i < _columns.ByPosition.Count ? _columns.ByPosition[i] : null;
            builder.Append(", ").Append(name ?? i.ToString(CultureInfo.InvariantCulture)).Append(" = ").Append(Field(i));
        }
        return true;
    }
}

/// <summary>
/// The names a CSV's header gives its columns, by position. A name used twice is given a number from its second
/// (<c>Name</c>, <c>Name 2</c>), and an empty one is reached only by position (Q662).
/// </summary>
public sealed class CsvColumns
{
    private readonly Dictionary<string, int> _positions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>None: a CSV without a header, whose fields are read by position.</summary>
    public static CsvColumns None { get; } = new([]);

    /// <summary>Makes them from the header's names, by position, null for one that's empty.</summary>
    public CsvColumns(IReadOnlyList<string?> byPosition)
    {
        ArgumentNullException.ThrowIfNull(byPosition);
        var names = new string?[byPosition.Count];
        for (var i = 0; i < byPosition.Count; i++)
        {
            if (string.IsNullOrEmpty(byPosition[i]))
                continue;
            var name = byPosition[i]!;
            for (var n = 2; _positions.ContainsKey(name); n++)
                name = $"{byPosition[i]} {n}";
            names[i] = name;
            _positions[name] = i;
        }
        ByPosition = names;
    }

    /// <summary>Each column's name, by position, or null for one without a name.</summary>
    public IReadOnlyList<string?> ByPosition { get; }

    /// <summary>The names, in order.</summary>
    public IEnumerable<string> Named => ByPosition.OfType<string>();

    /// <summary>The position of the column with a name, ignoring case, or null if there's none.</summary>
    public int? PositionOf(string name) => _positions.TryGetValue(name, out var position) ? position : null;
}

/// <summary>
/// What an XPath query found, as <c>Extract xpath=</c> emits it: an element, attribute or other node, or for a query that
/// gives a number, text or true or false rather than nodes, that <see cref="Value"/>. An element's child elements are
/// read by name, as <c>msg.title</c> (the text of the first), and its attributes by <c>@</c> and name, as
/// <c>msg["@href"]</c>, both matched exactly, as XML's names are (Q659).
/// </summary>
[Table("XmlNodes")]
public sealed record XmlNode : Message, IHasText, IHasDynamicMembers, IRecordable<XmlNode>
{
    private readonly XPathNavigator? _node;

    /// <summary>Makes one from a node a query found.</summary>
    /// <param name="node">The node, which it keeps a copy of to read children and attributes from.</param>
    /// <param name="index">Its place among the nodes the query found, counting from 0.</param>
    public XmlNode(XPathNavigator node, long index)
    {
        ArgumentNullException.ThrowIfNull(node);
        _node = node.Clone();
        Index = index;
        Name = node.LocalName.Length > 0 ? node.LocalName : null;
    }

    /// <summary>Makes one for a query that gave a value rather than nodes.</summary>
    /// <param name="value">A number (as a decimal where it's one), text, or true or false.</param>
    public XmlNode(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value is double number && !double.IsNaN(number) && !double.IsInfinity(number) && Math.Abs(number) < 7.9e28
            ? (decimal)number
            : value;
    }

    /// <summary>The text inside the node, or the value as text.</summary>
    public string Text => _node?.Value ?? Convert.ToString(Value, CultureInfo.InvariantCulture) ?? "";

    /// <summary>The node as XML, or null for a value.</summary>
    public string? Xml => _node?.OuterXml;

    /// <summary>An element's or attribute's local name, without its prefix; null for a value or a text node.</summary>
    public string? Name { get; }

    /// <summary>Its place among the nodes the query found, counting from 0.</summary>
    public long Index { get; }

    /// <summary>For a query that gives a number, text, or true or false rather than nodes: that value.</summary>
    public object? Value { get; }

    /// <summary>A child element's text by its local name, or an attribute's value by <c>@</c> and its name; or one of the node's own members.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        value = null;
        if (_node is { NodeType: XPathNodeType.Element } element)
        {
            if (name.StartsWith('@'))
            {
                var attribute = element.Clone();
                if (attribute.MoveToFirstAttribute())
                {
                    do
                    {
                        if (attribute.LocalName == name[1..])
                        {
                            value = attribute.Value;
                            return true;
                        }
                    }
                    while (attribute.MoveToNextAttribute());
                }
            }
            else
            {
                var child = element.Clone();
                if (child.MoveToFirstChild())
                {
                    do
                    {
                        if (child.NodeType == XPathNodeType.Element && child.LocalName == name)
                        {
                            value = child.Value;
                            return true;
                        }
                    }
                    while (child.MoveToNext());
                }
            }
        }
        value = name switch
        {
            "Text" => Text,
            "Xml" => Xml,
            "Name" => Name,
            "Index" => Index,
            "Value" => Value,
            _ => null,
        };
        return value is not null;
    }

    IEnumerable<string> IHasDynamicMembers.MemberNames
    {
        get
        {
            if (_node is not { NodeType: XPathNodeType.Element } element)
                yield break;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var attribute = element.Clone();
            if (attribute.MoveToFirstAttribute())
            {
                do
                {
                    if (seen.Add("@" + attribute.LocalName))
                        yield return "@" + attribute.LocalName;
                }
                while (attribute.MoveToNextAttribute());
            }
            var child = element.Clone();
            if (child.MoveToFirstChild())
            {
                do
                {
                    if (child.NodeType == XPathNodeType.Element && seen.Add(child.LocalName))
                        yield return child.LocalName;
                }
                while (child.MoveToNext());
            }
        }
    }

    static void IRecordable<XmlNode>.Write(XmlNode message, RecordWriter writer)
    {
        writer.Write("Index", message.Index);
        writer.Write("Xml", message.Xml);
        writer.Write("Value", message.Value);
    }

    static XmlNode IRecordable<XmlNode>.Read(RecordReader reader)
    {
        if (reader.Read<string>("Xml") is { } xml)
        {
            var document = new XPathDocument(XmlReader.Create(new StringReader(xml), ExtractXml.SafeSettings(maxCharacters: 0), (XmlParserContext?)null));
            var node = document.CreateNavigator();
            node.MoveToFirstChild();
            return new XmlNode(node, reader.Read<long>("Index"));
        }
        var value = reader.Read<object>("Value") ?? throw new FormatException("An XPath result needs its XML or its value.");
        return new XmlNode(value is string or bool ? value : reader.Read<decimal>("Value"));
    }

    /// <summary>Prints the node's name and XML, or the value.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        if (_node is null)
            builder.Append(", Value = ").Append(Value);
        else
            builder.Append(", Name = ").Append(Name).Append(", Index = ").Append(Index).Append(", Xml = ").Append(Xml);
        return true;
    }
}

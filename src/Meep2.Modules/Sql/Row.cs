using System.Globalization;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Modules;

/// <summary>
/// A row a <see cref="Query"/> read: its columns by name, as in <c>msg.Total</c>, or by position, as in <c>msg[0]</c>.
/// Its text, as <c>{msg}</c> and WriteLine give it, is the row as a JSON object.
/// </summary>
/// <remarks>
/// <para>
/// A column wins over a member every message has, so on a row read from a table of stored messages, <c>msg.Id</c> and
/// <c>msg.Created</c> are the stored message's, not the row's own (sql.md, Q768). Names are matched ignoring case, as
/// SQLite matches them; where two columns have the same name, as in a join, the first is read by name, and both by
/// position. Give them names of their own with <c>AS</c>.
/// </para>
/// <para>
/// Values follow the column's declared type where it says more than SQLite stores: <c>BOOLEAN</c> is true or false,
/// <c>DECIMAL</c> a decimal, <c>DATETIME</c> a UTC time, <c>UUID</c> a UUID, and <c>JSON</c> a value whose members
/// can be read in turn. Other values are as SQLite holds them: whole numbers, reals, text, bytes or null (Q767).
/// </para>
/// </remarks>
[DynamicMembersFirst]
public sealed record Row : Message, IHasText, IHasDynamicMembers, IHasDynamicElements, IRecordable<Row>
{
    private readonly string[] _columns;
    private readonly object?[] _values;
    private string? _text;

    /// <summary>Makes a row from its columns' names and values, in order.</summary>
    /// <param name="columns">The columns' names.</param>
    /// <param name="values">Their values.</param>
    /// <param name="sourceTable">The table every column came from, if they all came from one.</param>
    public Row(IReadOnlyList<string> columns, IReadOnlyList<object?> values, string? sourceTable = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(values);
        if (columns.Count != values.Count)
            throw new ArgumentException("A row has a value for each column.", nameof(values));
        _columns = [.. columns];
        _values = [.. values];
        SourceTable = sourceTable;
    }

    /// <summary>The columns' names, in order.</summary>
    public IReadOnlyList<string> Columns => _columns;

    /// <summary>The columns' values, in order.</summary>
    public IReadOnlyList<object?> Values => _values;

    /// <summary>
    /// The table every column came from, when they all came from one, as in <c>SELECT * FROM Orders</c>; null for a
    /// join's columns from two tables, or a column worked out, as <c>count(*)</c> is. Update and Delete without a table
    /// act on this one (Q769).
    /// </summary>
    public string? SourceTable { get; }

    /// <summary>A column's value by name, ignoring case; null if there's no such column.</summary>
    public object? this[string column] => TryGetMember(column, out var value) ? value : null;

    /// <summary>The row as a JSON object, its columns in order.</summary>
    string IHasText.Text => _text ??= ToJson();

    /// <summary>A column's value by name, ignoring case.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            if (string.Equals(_columns[i], name, StringComparison.OrdinalIgnoreCase))
            {
                value = _values[i];
                return true;
            }
        }
        value = null;
        return false;
    }

    IEnumerable<string> IHasDynamicMembers.MemberNames => _columns;

    /// <summary>A column's value by position, counting from 0.</summary>
    public bool TryGetElement(int position, out object? value)
    {
        var there = position >= 0 && position < _values.Length;
        value = there ? _values[position] : null;
        return there;
    }

    static void IRecordable<Row>.Write(Row message, RecordWriter writer)
    {
        writer.Write("Columns", message._columns.ToList());
        writer.Write("Values", message._values.ToList());
        writer.Write("SourceTable", message.SourceTable);
    }

    static Row IRecordable<Row>.Read(RecordReader reader)
    {
        var columns = reader.Read<List<string>>("Columns") ?? throw new FormatException("A row needs its columns.");
        var values = reader.Read<List<object?>>("Values") ?? throw new FormatException("A row needs its values.");
        return new Row(columns, values, reader.Read<string>("SourceTable"));
    }

    /// <summary>Prints the row's columns and values.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        for (var i = 0; i < _columns.Length; i++)
            builder.Append(", ").Append(_columns[i]).Append(" = ").Append(Convert.ToString(_values[i], CultureInfo.InvariantCulture));
        return true;
    }

    private string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            for (var i = 0; i < _columns.Length; i++)
            {
                json.WritePropertyName(_columns[i]);
                WriteValue(json, _values[i]);
            }
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteValue(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null:
                json.WriteNullValue();
                break;
            case bool flag:
                json.WriteBooleanValue(flag);
                break;
            case long whole:
                json.WriteNumberValue(whole);
                break;
            case double real when double.IsFinite(real):
                json.WriteNumberValue(real);
                break;
            case decimal number:
                json.WriteNumberValue(number);
                break;
            case DateTime time:
                json.WriteStringValue(time);
                break;
            case Guid id:
                json.WriteStringValue(id);
                break;
            case byte[] bytes:
                json.WriteBase64StringValue(bytes);
                break;
            case JsonElement element:
                element.WriteTo(json);
                break;
            default:
                json.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }
}

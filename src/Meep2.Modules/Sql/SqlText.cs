using System.Text;
using System.Text.RegularExpressions;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>
/// SQL written in a pipeline, with its holes passed as parameters (sql.md, Q762, Q763): checked when the pipeline loads,
/// and turned into a command's text and values for each message.
/// </summary>
internal static partial class SqlText
{
    /// <summary>What stands for hole <c>i</c> (counting from 0) in a command's text.</summary>
    public static string Placeholder(int i) => "@meep_" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// <paramref name="sql"/>, if each of its holes stands where SQL takes a value: not inside <c>'…'</c>, where a
    /// parameter is only text, nor inside <c>"…"</c>, <c>[…]</c> or <c>`…`</c>, where SQL takes a name (Q763).
    /// </summary>
    /// <exception cref="ArgumentException">A hole is inside quotes, saying how to write it.</exception>
    public static TextWithValues Checked(TextWithValues sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (!sql.WrittenInFull)
            return sql;
        if (sql.Parts.All(string.IsNullOrWhiteSpace))
            throw new ArgumentException("It needs some SQL.");
        var state = Quoting.None;
        for (var i = 0; i < sql.Holes.Count; i++)
        {
            state = Scan(sql.Parts[i], state);
            switch (state)
            {
                case Quoting.Text:
                    throw new ArgumentException(
                        $"{{{sql.Holes[i]}}} is inside quotes. A hole's value is passed to SQLite beside the SQL, and in quotes it would only be text. "
                        + $"Write it without quotes, as in Name = {{msg.Name}}; to put text around it, write '%' || {{msg.Name}} || '%'.");
                case Quoting.Name:
                    throw new ArgumentException(
                        $"{{{sql.Holes[i]}}} is inside quotes that make a table's or column's name. A hole can only be a value, so its table or column has to be written in the pipeline.");
            }
        }
        return sql;
    }

    /// <summary>The command's text and values for a message, the holes' values as SQLite stores them.</summary>
    /// <exception cref="EvaluationException">A hole couldn't be worked out for the message.</exception>
    /// <exception cref="InvalidOperationException">A hole's value can't be stored, saying why.</exception>
    public static SqlCommandText For(TextWithValues sql, Message message)
    {
        var made = sql.For(message, Placeholder);
        var values = new object[made.Values.Count];
        for (var i = 0; i < values.Length; i++)
        {
            try
            {
                values[i] = SqliteColumnTypes.Default.Store(made.Values[i]).Stored;
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException($"{{{sql.Holes[i]}}} {exception.Message}", exception);
            }
        }
        return new SqlCommandText(made.Text, values);
    }

    /// <summary>
    /// A clearer reason than SQLite's when its error is about a hole: <c>near "@meep_1": syntax error</c> means the hole
    /// stood where SQL takes a name or a keyword, which a value can't be.
    /// </summary>
    public static string Explain(string reason, TextWithValues? sql)
    {
        if (sql is null || NearPlaceholder().Match(reason) is not { Success: true } match)
            return reason;
        var i = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 1;
        return i >= 0 && i < sql.Holes.Count
            ? $"{{{sql.Holes[i]}}} stands where SQL needs a name or a keyword, and a hole can only be a value ({reason})"
            : reason;
    }

    /// <summary>A name as SQL writes it, in double quotes, so any name works, keywords and spaces included.</summary>
    public static string Name(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    [GeneratedRegex("near \"@meep_([0-9]+)\"")]
    private static partial Regex NearPlaceholder();

    private enum Quoting
    {
        None,
        Text,
        Name,
        LineComment,
        BlockComment,
    }

    // Where a piece of SQL leaves the reader, starting from where the piece before left it: outside quotes, or in a
    // comment, since a hole in quotes is refused before the next piece is read. Each kind of quote ends at its own closing
    // character; a doubled quote inside reads as closing and opening again, which leaves the state as it was.
    private static Quoting Scan(string text, Quoting state)
    {
        var nameClose = '"';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (state)
            {
                case Quoting.Text when c == '\'':
                case Quoting.Name when c == nameClose:
                    state = Quoting.None;
                    break;
                case Quoting.LineComment when c == '\n':
                    state = Quoting.None;
                    break;
                case Quoting.BlockComment when c == '*' && i + 1 < text.Length && text[i + 1] == '/':
                    state = Quoting.None;
                    i++;
                    break;
                case Quoting.None:
                    switch (c)
                    {
                        case '\'':
                            state = Quoting.Text;
                            break;
                        case '"' or '`' or '[':
                            state = Quoting.Name;
                            nameClose = c == '[' ? ']' : c;
                            break;
                        case '-' when i + 1 < text.Length && text[i + 1] == '-':
                            state = Quoting.LineComment;
                            i++;
                            break;
                        case '/' when i + 1 < text.Length && text[i + 1] == '*':
                            state = Quoting.BlockComment;
                            i++;
                            break;
                    }
                    break;
            }
        }
        return state;
    }
}

/// <summary>A command's text, with a placeholder for each hole, and the values for them, in order.</summary>
/// <param name="Text">The SQL.</param>
/// <param name="Values">Each placeholder's value, as SQLite stores it.</param>
internal sealed record SqlCommandText(string Text, IReadOnlyList<object> Values);

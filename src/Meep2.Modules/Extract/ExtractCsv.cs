using System.Globalization;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Reads a message's text as CSV and emits a <see cref="CsvRow"/> for each row, its fields named by the header. In
/// Meeplang: <c>Extract csv=","</c>, or <c>csv=";"</c> or <c>csv="\t"</c>; <c>header=false</c> for a file without one
/// (extract.md, Q662). Fields stay text.
/// </summary>
[Verb("Extract", Inflection = "CSV")]
[Emits(typeof(CsvRow))]
[Sensitivity(Sensitivity.Benign)]
public sealed class ExtractCsv(ExtractCsvParameters parameters) : AInflection<IHasText>
{
    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (ExtractText.Of(ExtractText.Source(message, parameters.From)) is not { } text)
            return;
        var rows = new CsvReader(text, parameters.Csv[0], parameters.Quote[0]);
        var columns = CsvColumns.None;
        var index = 0L;
        try
        {
            if (parameters.Header)
            {
                if (!rows.TryRead(out _, out var header))
                    return;
                columns = new CsvColumns([.. header.Select(name => name.ToString())]);
            }
            while (rows.TryRead(out var row, out var fields))
            {
                await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                context.Emit(new CsvRow(row, fields, columns, index++));
            }
        }
        catch (FormatException exception)
        {
            context.EmitError($"Extract couldn't read this CSV past {index:N0} rows: {exception.Message}", exception);
        }
    }
}

/// <summary>Parameters for <see cref="ExtractCsv"/>.</summary>
public sealed record ExtractCsvParameters
{
    /// <summary>The character between fields: <c>","</c>, <c>";"</c>, <c>"\t"</c> or any other.</summary>
    public required string Csv
    {
        get;
        init => field = value is { Length: 1 } and not ("\r" or "\n" or "\"")
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Csv), "csv= takes the one character between fields, such as \",\", \";\" or \"\\t\".");
    }

    /// <summary>Whether the first row names the columns. True unless set.</summary>
    public bool Header { get; init; } = true;

    /// <summary>The character a field is quoted with. <c>"</c> unless set.</summary>
    public string Quote
    {
        get;
        init => field = value is { Length: 1 } and not ("\r" or "\n")
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Quote), "quote= takes the one character fields are quoted with, such as \"'\".");
    } = "\"";

    /// <summary>What to read instead of the message's own text, worked out for each message, as <c>from=msg.body</c>.</summary>
    public Computed<object?>? From { get; init; }
}

/// <summary>
/// Reads CSV to RFC 4180 from text in memory, a row at a time: fields may be quoted, a quote doubled inside one is a
/// quote, and a quoted field may hold separators and line ends. Rows end with <c>\r\n</c>, <c>\n</c> or <c>\r</c>; an
/// empty line isn't a row; a byte-order mark at the start is skipped. A field that needs no unquoting is part of the
/// text rather than a copy. Lenient where files often are: a quote inside an unquoted field is itself, and text after
/// a closing quote is kept.
/// </summary>
public sealed class CsvReader(ReadOnlyMemory<char> text, char separator, char quote)
{
    private int _position = text.Span is ['\uFEFF', ..] ? 1 : 0;
    private long _row;

    /// <summary>The next row as written and its fields, or false at the end.</summary>
    /// <exception cref="FormatException">A quoted field isn't closed before the text ends.</exception>
    public bool TryRead(out ReadOnlyMemory<char> row, out ReadOnlyMemory<char>[] fields)
    {
        var span = text.Span;

        // Empty lines aren't rows.
        while (_position < span.Length && span[_position] is '\r' or '\n')
            _position++;
        if (_position >= span.Length)
        {
            row = default;
            fields = [];
            return false;
        }

        _row++;
        var start = _position;
        var found = new List<ReadOnlyMemory<char>>();
        while (true)
        {
            found.Add(span[_position] == quote ? Quoted(span) : Unquoted(span));
            if (_position < span.Length && span[_position] == separator)
            {
                _position++;
                if (_position >= span.Length || span[_position] is '\r' or '\n')
                    found.Add(ReadOnlyMemory<char>.Empty); // a separator at the end of the row leaves an empty field
                else
                    continue;
            }
            break;
        }
        row = text[start.._position];
        if (_position < span.Length && span[_position] == '\r')
            _position++;
        if (_position < span.Length && span[_position] == '\n')
            _position++;
        fields = [.. found];
        return true;
    }

    // A field up to the next separator or line end, as it is.
    private ReadOnlyMemory<char> Unquoted(ReadOnlySpan<char> span)
    {
        var start = _position;
        var length = span[start..].IndexOfAny(separator, '\r', '\n');
        _position = length < 0 ? span.Length : start + length;
        return text[start.._position];
    }

    // A quoted field: what's inside the quotes, with doubled quotes made single, and anything after the closing quote.
    private ReadOnlyMemory<char> Quoted(ReadOnlySpan<char> span)
    {
        var opened = _position;
        var start = ++_position;
        StringBuilder? unquoted = null;
        while (true)
        {
            var at = span[_position..].IndexOf(quote);
            if (at < 0)
                throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"the quote that opens a field in row {_row:N0}, at character {opened + 1:N0}, isn't closed."));
            _position += at;
            if (_position + 1 < span.Length && span[_position + 1] == quote)
            {
                (unquoted ??= new StringBuilder()).Append(span[start..(_position + 1)]);
                _position += 2;
                start = _position;
                continue;
            }
            var inside = unquoted is null ? text[start.._position] : unquoted.Append(span[start.._position]).ToString().AsMemory();
            _position++; // the closing quote
            if (_position >= span.Length || span[_position] == separator || span[_position] is '\r' or '\n')
                return inside;
            var after = Unquoted(span);
            return string.Concat(inside.Span, after.Span).AsMemory();
        }
    }
}

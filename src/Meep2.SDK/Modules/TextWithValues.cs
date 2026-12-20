using System.Globalization;
using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// Text a verb hands to another language, such as the SQL in <c>Query "SELECT * FROM Orders WHERE Id = {msg.Id}"</c>,
/// with each <c>{…}</c> hole kept apart as a value rather than pasted into the text. The verb puts a placeholder of
/// its language's where each hole was, and passes the values beside the text, so nothing a message holds can change
/// what the text says. A parameter of this type takes one.
/// </summary>
/// <remarks>
/// Written in the pipeline, the text is the same for every message and only the holes' values vary
/// (<see cref="WrittenInFull"/>). A pipeline may also give an expression that reads the message, as in
/// <c>Query msg.Sql</c>: then the message chose the whole text, there are no holes, and a verb should treat it as it
/// treats a path a message chose (lineage-holds.md, Q372; sql.md, Q765).
/// </remarks>
public sealed class TextWithValues
{
    private readonly string[] _parts;
    private readonly Computed<object?>[] _holes;
    private readonly string?[] _formats;

    private TextWithValues(string[] parts, Computed<object?>[] holes, string?[] formats, Computed<string>? chosen)
    {
        _parts = parts;
        _holes = holes;
        _formats = formats;
        Chosen = chosen;
    }

    /// <summary>The text written around the holes, one more piece than there are holes; one empty piece for text a message chooses.</summary>
    public IReadOnlyList<string> Parts => _parts;

    /// <summary>The holes, in order, each worked out for a message.</summary>
    public IReadOnlyList<Computed<object?>> Holes => _holes;

    /// <summary>For text a message chooses, as in <c>Query msg.Sql</c>, the text worked out for each message; otherwise null.</summary>
    public Computed<string>? Chosen { get; }

    /// <summary>Whether the pipeline wrote the text, so a message can only give the holes' values, never the text around them.</summary>
    public bool WrittenInFull => Chosen is null;

    /// <summary>
    /// Text written in the pipeline: <paramref name="parts"/> around <paramref name="holes"/>, with one more part than
    /// holes. A hole's format, as in <c>{msg.Created:yyyy-MM-dd}</c>, makes its value that text.
    /// </summary>
    /// <param name="parts">The text around the holes.</param>
    /// <param name="holes">The holes.</param>
    /// <param name="formats">Each hole's format, or null for one without; null for none at all.</param>
    public static TextWithValues Written(IReadOnlyList<string> parts, IReadOnlyList<Computed<object?>> holes, IReadOnlyList<string?>? formats = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(holes);
        if (parts.Count != holes.Count + 1)
            throw new ArgumentException("Text with holes has one more part than holes.", nameof(parts));
        if (formats is not null && formats.Count != holes.Count)
            throw new ArgumentException("Give a format, or null, for each hole.", nameof(formats));
        return new TextWithValues([.. parts], [.. holes], formats is null ? new string?[holes.Count] : [.. formats], chosen: null);
    }

    /// <summary>Text written in the pipeline without holes.</summary>
    public static TextWithValues Constant(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new TextWithValues([text], [], [], chosen: null);
    }

    /// <summary>Text a message chooses, as in <c>Query msg.Sql</c>.</summary>
    public static TextWithValues FromMessage(Computed<string> text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new TextWithValues([""], [], [], text);
    }

    /// <summary>
    /// The text and values for one message: the text with <paramref name="placeholder"/>'s answer for each hole, counting
    /// from 0, in its place, and each hole's value in the same order.
    /// </summary>
    /// <param name="message">The message the holes read.</param>
    /// <param name="placeholder">What stands for hole <c>i</c> in the text, such as <c>@p0</c>.</param>
    /// <exception cref="EvaluationException">A hole, or text the message chose, couldn't be worked out for this message.</exception>
    public TextAndValues For(Message message, Func<int, string> placeholder)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(placeholder);
        if (Chosen is not null)
            return new TextAndValues(Chosen.Evaluate(message) ?? "", []);
        if (_holes.Length == 0)
            return new TextAndValues(_parts[0], []);
        var values = new object?[_holes.Length];
        var text = new System.Text.StringBuilder(_parts[0]);
        for (var i = 0; i < _holes.Length; i++)
        {
            var value = _holes[i].Evaluate(message);
            values[i] = _formats[i] is { } format && value is IFormattable formattable
                ? formattable.ToString(format, CultureInfo.InvariantCulture)
                : value;
            text.Append(placeholder(i)).Append(_parts[i + 1]);
        }
        return new TextAndValues(text.ToString(), values);
    }

    /// <summary>The text as written, with each hole shown as <c>{…}</c>, for errors.</summary>
    public override string ToString() =>
        Chosen is not null ? Chosen.ToString() ?? "" : string.Concat(_parts.Select((part, i) => i < _holes.Length ? part + "{" + _holes[i] + "}" : part));
}

/// <summary>Text, and the values that go with its placeholders, in order: what <see cref="TextWithValues.For"/> makes for one message.</summary>
/// <param name="Text">The text, with a placeholder where each hole was.</param>
/// <param name="Values">Each hole's value, in the order of the placeholders.</param>
public sealed record TextAndValues(string Text, IReadOnlyList<object?> Values);

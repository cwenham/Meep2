using System.Diagnostics.CodeAnalysis;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Splits a message's text at a separator and emits a <see cref="TextPart"/> for each piece, in order. In Meeplang:
/// <c>Extract split=lines</c> for any line end, or <c>Extract split=","</c>, <c>split="\t"</c> or any text of one or
/// more characters (extract.md, Q655). Each piece refers to the text it came from rather than copying it (Q665).
/// </summary>
[Verb("Extract", Inflection = "Split")]
[Emits(typeof(TextPart))]
[Sensitivity(Sensitivity.Benign)]
public sealed class ExtractSplit(ExtractSplitParameters parameters) : AInflection<IHasText>
{
    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (ExtractText.Of(ExtractText.Source(message, parameters.From)) is not { } text)
            return;
        var pieces = new TextSplitter(text, parameters.Split, parameters.SkipEmpty);
        var index = 0L;
        while (pieces.TryNext(out var piece))
        {
            await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
            context.Emit(TextPart.Of(piece, index++));
        }
    }
}

/// <summary>Parameters for <see cref="ExtractSplit"/>.</summary>
public sealed record ExtractSplitParameters
{
    /// <summary>Where to split: <c>lines</c> for any line end (<c>\r\n</c>, <c>\n</c> or <c>\r</c>), or text of one or more characters.</summary>
    public required TextSeparator Split { get; init; }

    /// <summary>Whether empty pieces, as between two separators together, are left out. True unless set (Q655).</summary>
    public bool SkipEmpty { get; init; } = true;

    /// <summary>What to read instead of the message's own text, worked out for each message, as <c>from=msg.body</c>.</summary>
    public Computed<object?>? From { get; init; }
}

/// <summary>Where <c>Extract split=</c> splits a text: at any line end, or at a separator of one or more characters.</summary>
public readonly record struct TextSeparator : IParsable<TextSeparator>
{
    private TextSeparator(string? text) => Text = text;

    /// <summary>Any line end: <c>\r\n</c>, <c>\n</c> or <c>\r</c>.</summary>
    public static TextSeparator Lines { get; } = new(null);

    /// <summary>The separator, or null for any line end.</summary>
    public string? Text { get; }

    /// <summary>Whether it splits at any line end.</summary>
    public bool IsLines => Text is null;

    /// <summary>Whether it's made only of line ends, so a text ending with one has no empty piece after it.</summary>
    public bool EndsLines => Text is null || Text.All(c => c is '\r' or '\n');

    /// <summary>A separator of one or more characters.</summary>
    public static TextSeparator Of(string text) =>
        string.IsNullOrEmpty(text)
            ? throw new FormatException("split= needs one or more characters to split at, such as \",\" or \"\\t\", or lines for any line end.")
            : new(text);

    /// <summary>Reads <c>lines</c> as any line end, and any other text as itself.</summary>
    public static TextSeparator Parse(string s, IFormatProvider? provider) =>
        s == "lines" ? Lines : Of(s);

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TextSeparator result)
    {
        result = s is null or "" ? default : Parse(s, provider);
        return s is not (null or "");
    }

    /// <summary>The separator, or <c>lines</c>.</summary>
    public override string ToString() => Text ?? "lines";
}

/// <summary>
/// The pieces of a text between separators, one at a time, each part of the text rather than a copy. A single line end
/// at the very end of the text doesn't make an empty last piece, since files end that way (Q655).
/// </summary>
public sealed class TextSplitter(ReadOnlyMemory<char> text, TextSeparator separator, bool skipEmpty)
{
    private int _position;
    private bool _done = text.IsEmpty;

    /// <summary>The next piece, or false when there are no more.</summary>
    public bool TryNext(out ReadOnlyMemory<char> piece)
    {
        while (!_done)
        {
            var rest = text.Span[_position..];
            var (at, length) = Find(rest);
            if (at < 0)
            {
                _done = true;
                piece = text[_position..];
                if (piece.IsEmpty && (skipEmpty || (_position > 0 && separator.EndsLines)))
                    return false;
                return true;
            }
            piece = text.Slice(_position, at);
            _position += at + length;
            if (!piece.IsEmpty || !skipEmpty)
                return true;
        }
        piece = default;
        return false;
    }

    // Where the next separator is in what's left, and how long it is there: a \r\n counts as one line end.
    private (int At, int Length) Find(ReadOnlySpan<char> rest)
    {
        if (separator.Text is { } text)
            return (rest.IndexOf(text, StringComparison.Ordinal), text.Length);
        var at = rest.IndexOfAny('\r', '\n');
        return (at, at >= 0 && rest[at] == '\r' && at + 1 < rest.Length && rest[at + 1] == '\n' ? 2 : 1);
    }
}

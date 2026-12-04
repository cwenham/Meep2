using System.Text.Encodings.Web;

namespace Meep2.Scripting.Templates;

/// <summary>
/// How values written into a template's output are escaped, by the output's media type (render.md, Q398): HTML and
/// XML, SVG included, escape their markup; JSON escapes as JSON; Markdown puts a backslash before its marks; and every
/// type drops control characters but new lines, tabs and carriage returns, so a value can't send a printer or a
/// terminal commands, nor make XML that won't parse. Only values are escaped, as they're written out: the template's
/// own text never is, and the template reads values as they are.
/// </summary>
public static class TemplateEscaping
{
    /// <summary>The media type of what a template file makes, from the extension before its language's: <c>report.html.liquid</c> is <c>text/html</c>.</summary>
    /// <param name="path">The template's file name or path.</param>
    /// <returns>Its media type, or <c>text/plain</c> when the name doesn't say.</returns>
    public static string MediaTypeOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var inner = Path.GetExtension(Path.GetFileNameWithoutExtension(path));
        return inner.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html",
            ".xhtml" => "application/xhtml+xml",
            ".xml" => "application/xml",
            ".svg" => "image/svg+xml",
            ".json" => "application/json",
            ".md" or ".markdown" => "text/markdown",
            ".csv" => "text/csv",
            ".css" => "text/css",
            _ => "text/plain",
        };
    }

    /// <summary>The encoder for values written into output of a media type, or none when <paramref name="escape"/> is off.</summary>
    public static TextEncoder For(string mediaType, bool escape)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        if (!escape)
            return Fluid.NullEncoder.Default;
        var type = mediaType.Split(';')[0].Trim().ToLowerInvariant();
        if (type is "text/html" or "application/xml" or "text/xml" || type.EndsWith("+xml", StringComparison.Ordinal))
            return s_markup;
        if (type == "application/json" || type.EndsWith("+json", StringComparison.Ordinal))
            return s_json;
        if (type == "text/markdown")
            return s_markdown;
        return s_plain;
    }

    /// <summary>Whether a character is a control character that's dropped: all but tab, new line and carriage return.</summary>
    internal static bool IsDropped(int scalar) =>
        scalar is < 0x20 and not ('\t' or '\n' or '\r') || scalar is >= 0x7F and <= 0x9F;

    private const string MarkdownMarks = "\\`*_{}[]()#+-!|<>~=";

    private static readonly TextEncoder s_plain = new Replacing(scalar => IsDropped(scalar) ? "" : null);

    // A backslash before each of Markdown's marks, so a value prints its stars and hashes rather than turning bold or
    // into a heading, or cutting a receipt printer's paper with ---.
    private static readonly TextEncoder s_markdown = new Replacing(scalar =>
        IsDropped(scalar) ? "" : scalar < 0x80 && MarkdownMarks.Contains((char)scalar, StringComparison.Ordinal) ? "\\" + (char)scalar : null);

    private static readonly TextEncoder s_markup = new Replacing(scalar => scalar switch
    {
        '&' => "&amp;",
        '<' => "&lt;",
        '>' => "&gt;",
        '"' => "&quot;",
        '\'' => "&#39;",
        _ when IsDropped(scalar) => "",
        _ => null,
    });

    private static readonly TextEncoder s_json = new Replacing(scalar => scalar switch
    {
        '"' => "\\\"",
        '\\' => "\\\\",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        _ when IsDropped(scalar) => "",
        _ => null,
    });

    // Writes each character as itself, or as what replace gives for it: "" drops it, and null keeps it.
    private sealed class Replacing(Func<int, string?> replace) : TextEncoder
    {
        public override int MaxOutputCharactersPerInputCharacter => 6;

        public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
        {
            for (var i = 0; i < textLength; i++)
            {
                if (WillEncode(text[i]))
                    return i;
            }
            return -1;
        }

        public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten)
        {
            numberOfCharactersWritten = 0;
            var text = replace(unicodeScalar) ?? char.ConvertFromUtf32(unicodeScalar);
            if (text.Length > bufferLength)
                return false;
            for (var i = 0; i < text.Length; i++)
                buffer[i] = text[i];
            numberOfCharactersWritten = text.Length;
            return true;
        }

        public override bool WillEncode(int unicodeScalar) => replace(unicodeScalar) is not null;
    }
}

using System.Globalization;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// What every inflection of <c>Extract</c> reads: a message's text, or the value <c>from=</c> reads from it
/// (extract.md, Q664), as characters that may belong to a larger text, so a piece of a piece isn't copied (Q665).
/// </summary>
public static class ExtractText
{
    /// <summary>The value to read: the message itself, or what <paramref name="from"/> makes of it.</summary>
    public static object? Source(IHasText message, Computed<object?>? from) =>
        from is null ? message : from.Evaluate((Message)message);

    /// <summary>
    /// A value as text: a message's, text itself, a JSON string's, other JSON as written, or anything else as it
    /// prints. Null for nothing, or JSON's null, which has no text to read.
    /// </summary>
    public static ReadOnlyMemory<char>? Of(object? value) => value switch
    {
        null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        IHasTextMemory memory => memory.TextMemory,
        IHasText text => text.Text.AsMemory(),
        string text => text.AsMemory(),
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString().AsMemory(),
        JsonElement json => json.GetRawText().AsMemory(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture).AsMemory(),
    };
}

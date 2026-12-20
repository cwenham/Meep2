using Meep2.SDK.Messages;

namespace Meep2.Codec;

/// <summary>
/// The CBOR tags the codec writes besides the standard ones (37 for a GUID, 2 and 3 for big integers, 4 for a decimal
/// fraction). They're in the range anyone may take, and only mean these things inside a Meep recording.
/// </summary>
internal static class Tags
{
    /// <summary>A UUID, as RFC 9562 bytes (RFC 8949's registry; <see cref="System.Formats.Cbor.CborTag"/> doesn't name it).</summary>
    public const ulong Uuid = 37;

    /// <summary>A <see cref="DateTime"/>: its ticks, for UTC; or [ticks, kind] for local or unspecified.</summary>
    public const ulong Time = 48100;

    /// <summary>A <see cref="DateTimeOffset"/>: [UTC ticks, offset in minutes].</summary>
    public const ulong TimeOffset = 48101;

    /// <summary>A <see cref="TimeSpan"/>: its ticks.</summary>
    public const ulong Duration = 48102;

    /// <summary>A message held as a value: the number of its entry, earlier in the segment.</summary>
    public const ulong Entry = 48103;

    /// <summary>A record that isn't a message: [its type's number in the segment's table, {field number: value}].</summary>
    public const ulong Object = 48104;

    /// <summary>JSON, held as CBOR: a string here is a JSON string, not text.</summary>
    public const ulong Json = 48105;

    /// <summary>A value cut short at <c>bodies=</c>: [what was kept, its whole length in bytes, its SHA-256].</summary>
    public const ulong Cut = 48106;

    /// <summary>An exception: [its type's name, its message, its stack trace, the exception inside it or null].</summary>
    public const ulong Exception = 48107;

    /// <summary>A module, such as the gate that refused a message: its number in the segment's table of modules.</summary>
    public const ulong Module = 48108;

    /// <summary>A dictionary whose keys don't care about case, such as HTTP headers.</summary>
    public const ulong FoldedKeys = 48109;
}

/// <summary>A message held as a value, read back: the number of its entry in the segment.</summary>
internal readonly record struct EntryRef(int Index);

/// <summary>A module held as a value, read back: its number in the segment's table of modules.</summary>
internal readonly record struct ModuleRef(int Index);

/// <summary>A record that isn't a message, read back: its type's number in the segment's table, and its fields.</summary>
internal sealed record ObjectValue(int TypeIndex, IReadOnlyList<FieldValue> Fields);

/// <summary>A field of a message or record, read back: its number in its type's list of fields, and its value.</summary>
internal readonly record struct FieldValue(int Field, object? Value);

/// <summary>JSON, read back as the values CBOR held it as.</summary>
internal sealed record JsonValue(object? Value);

/// <summary>A dictionary, read back, in the order it was written.</summary>
internal sealed record MapValue(IReadOnlyList<KeyValuePair<object?, object?>> Pairs, bool FoldedKeys);

/// <summary>A value cut short at <c>bodies=</c>: what was kept (text or bytes), its whole length in bytes, and its SHA-256 (Q430).</summary>
public sealed record CutValue(object Kept, long Length, ReadOnlyMemory<byte> Sha256)
{
    /// <summary>"[1048576 of 5242880 bytes kept]".</summary>
    public override string ToString() => $"[{KeptLength} of {Length} bytes kept]";

    private long KeptLength => Kept switch
    {
        string text => System.Text.Encoding.UTF8.GetByteCount(text),
        ReadOnlyMemory<byte> bytes => bytes.Length,
        _ => 0,
    };
}

/// <summary>The text a header or other secret is replaced with in a recording (Q431).</summary>
public static class LeftOut
{
    /// <summary><c>[left out]</c>.</summary>
    public const string Text = SDK.Messages.SecretHeaders.LeftOut;
}

/// <summary>A message's emitter as a recording names it: its number in the recorded pipeline, its verb, name and inflection.</summary>
/// <param name="Number">Its position in the pipeline that was recorded, counting from 1.</param>
/// <param name="Verb">Its verb, such as <c>Listen</c>.</param>
/// <param name="Name">The name given with <c>as Name</c>, or null.</param>
/// <param name="Inflection">The inflection that did the work, or null.</param>
public sealed record RecordedModule(int Number, string Verb, string? Name, string? Inflection)
{
    /// <summary>Its name, or its verb and number, as a module prints.</summary>
    public override string ToString() => Name ?? $"{Verb} #{Number}";
}

/// <summary>Errors in a recording that make it unreadable from that point: cut short, tampered with, or not a recording.</summary>
public sealed class RecordingFormatException(string message, Exception? inner = null) : FormatException(message, inner);

/// <summary>A message read back from a recording, with what's needed to replay it.</summary>
/// <param name="Message">The message, with its recorded ID, time, content and family.</param>
/// <param name="Emitter">The module that emitted it in the pipeline that was recorded, if the recording says.</param>
/// <param name="Lifetime">How long it had left to live when it was made, or null if it didn't expire.</param>
public sealed record ReadMessage(Message Message, RecordedModule? Emitter, TimeSpan? Lifetime)
{
    /// <summary>
    /// The message, with its recorded lifetime starting now on <paramref name="clock"/>: for one read with
    /// <see cref="BuildOptions.ToEmit"/>, just before it's emitted again. One recorded without a lifetime gets none.
    /// </summary>
    public Message Renewed(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        Message.ExpiresTimestamp = Lifetime is { } lifetime ? Deadlines.After(clock, lifetime) : 0;
        Message.ExpiresClock = clock;
        return Message;
    }

    /// <summary>
    /// The message, with the time it had left when its sender wrote it, at <paramref name="sent"/> on the sender's clock,
    /// starting now on <paramref name="clock"/>, so clocks that disagree don't change it (meep-transport.md, Q462). Null
    /// if it had no time left. One sent without a deadline gets none.
    /// </summary>
    public Message? Arrived(TimeProvider clock, DateTime sent)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (Lifetime is not { } lifetime)
            return Renewed(clock);
        var left = Message.Created.ToUniversalTime() + lifetime - sent.ToUniversalTime();
        if (left <= TimeSpan.Zero)
            return null;
        Message.ExpiresTimestamp = Deadlines.After(clock, left);
        Message.ExpiresClock = clock;
        return Message;
    }
}

/// <summary>The messages a segment recorded, read back, and why any couldn't be made into what they were recorded as.</summary>
/// <param name="Messages">The messages, in the order they were recorded.</param>
/// <param name="Problems">Why the first few entries that couldn't be read were made into stubs instead.</param>
public sealed record ReadSegment(IReadOnlyList<ReadMessage> Messages, IReadOnlyList<string> Problems);

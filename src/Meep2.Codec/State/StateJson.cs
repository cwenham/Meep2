using System.Buffers;
using System.Formats.Cbor;
using System.Globalization;
using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Codec.State;

/// <summary>
/// A saved value as JSON, as <c>meep state show --json</c> gives it: numbers, text, lists and fields as they are, times in
/// UTC as ISO 8601, durations as Meeplang writes them, GUIDs as text, bytes in base64, and each message made again and
/// written as the daemon writes messages.
/// </summary>
internal static class StateJson
{
    public static JsonElement Of(CborReader reader, SavedMessages messages, Action<Utf8JsonWriter, Message> message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, reader, messages, message, 0);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, CborReader reader, SavedMessages messages, Action<Utf8JsonWriter, Message> message, int depth)
    {
        if (depth > 64)
        {
            reader.SkipValue();
            writer.WriteNullValue();
            return;
        }
        switch (reader.PeekState())
        {
            case CborReaderState.Null:
                reader.ReadNull();
                writer.WriteNullValue();
                break;
            case CborReaderState.Boolean:
                writer.WriteBooleanValue(reader.ReadBoolean());
                break;
            case CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger:
                writer.WriteNumberValue(reader.ReadInt64());
                break;
            case CborReaderState.HalfPrecisionFloat or CborReaderState.SinglePrecisionFloat or CborReaderState.DoublePrecisionFloat:
                var number = reader.ReadDouble();
                if (double.IsFinite(number))
                    writer.WriteNumberValue(number);
                else
                    writer.WriteStringValue(number.ToString(CultureInfo.InvariantCulture));
                break;
            case CborReaderState.TextString:
                writer.WriteStringValue(reader.ReadTextString());
                break;
            case CborReaderState.ByteString:
                writer.WriteBase64StringValue(reader.ReadByteString());
                break;
            case CborReaderState.StartArray:
                reader.ReadStartArray();
                writer.WriteStartArray();
                while (reader.PeekState() != CborReaderState.EndArray)
                    Write(writer, reader, messages, message, depth + 1);
                reader.ReadEndArray();
                writer.WriteEndArray();
                break;
            case CborReaderState.Tag:
                var tag = (ulong)reader.ReadTag();
                if (tag == Tags.Time)
                    writer.WriteStringValue(new DateTime(Math.Clamp(reader.ReadInt64(), 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture));
                else if (tag == Tags.Duration)
                    writer.WriteStringValue(Meep2.Shared.DurationText.Write(TimeSpan.FromTicks(reader.ReadInt64())));
                else if (tag == Tags.Uuid)
                    writer.WriteStringValue(new Guid(reader.ReadByteString(), bigEndian: true).ToString());
                else if (tag == Tags.Entry)
                    WriteMessage(writer, reader.ReadByteString(), messages, message);
                else
                    Write(writer, reader, messages, message, depth + 1);
                break;
            default:
                reader.SkipValue();
                writer.WriteNullValue();
                break;
        }
    }

    // A saved message made again and written whole, or why it can't be.
    private static void WriteMessage(Utf8JsonWriter writer, byte[] segment, SavedMessages messages, Action<Utf8JsonWriter, Message> message)
    {
        Message made;
        try
        {
            made = messages.Make(segment);
        }
        catch (RecordingFormatException exception)
        {
            writer.WriteStartObject();
            writer.WriteString("unreadable", exception.Message);
            writer.WriteEndObject();
            return;
        }
        message(writer, made);
    }
}

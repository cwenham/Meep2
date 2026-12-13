using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Meep2.Client;

/// <summary>
/// A subscription's CBOR frame as the JSON it stands for, for a client that reads every frame as JSON. The daemon's
/// binary frames use only maps, arrays, numbers, text, booleans and null, so that is what this reads; a client that
/// needs the CBOR itself can read the frame's bytes from <see cref="DaemonSocket.Last"/>.
/// </summary>
internal static class CborJson
{
    // Link keys have > in them, which the default escapes as \u003E: six bytes for one, a thousand times an update.
    // Nothing reads these frames as HTML, so only what JSON itself needs is escaped.
    private static readonly JsonWriterOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A CBOR frame as the JSON it stands for, as a client in .NET can read it.</summary>
    public static JsonElement ToJson(ReadOnlyMemory<byte> cbor)
    {
        var reader = new Reader(cbor.Span);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, Relaxed))
            reader.Copy(writer);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _at;

        public void Copy(Utf8JsonWriter writer)
        {
            var head = Next();
            var major = head >> 5;
            var info = head & 0x1f;
            switch (major)
            {
                case 0:
                    writer.WriteNumberValue(Unsigned(info));
                    break;
                case 1:
                    writer.WriteNumberValue(-1 - (long)Unsigned(info));
                    break;
                case 2:
                    writer.WriteBase64StringValue(Bytes(info));
                    break;
                case 3:
                    writer.WriteStringValue(Text(info));
                    break;
                case 4:
                    writer.WriteStartArray();
                    if (info == 31)
                    {
                        while (Peek() != 0xff)
                            Copy(writer);
                        _at++;
                    }
                    else
                    {
                        var count = checked((int)Unsigned(info));
                        for (var i = 0; i < count; i++)
                            Copy(writer);
                    }
                    writer.WriteEndArray();
                    break;
                case 5:
                    writer.WriteStartObject();
                    if (info == 31)
                    {
                        while (Peek() != 0xff)
                        {
                            writer.WritePropertyName(Text(Next() & 0x1f));
                            Copy(writer);
                        }
                        _at++;
                    }
                    else
                    {
                        var count = checked((int)Unsigned(info));
                        for (var i = 0; i < count; i++)
                        {
                            writer.WritePropertyName(Text(Next() & 0x1f));
                            Copy(writer);
                        }
                    }
                    writer.WriteEndObject();
                    break;
                case 6:
                    // A tag says what a value means, which JSON has no way to keep; its value is enough here.
                    _ = Unsigned(info);
                    Copy(writer);
                    break;
                case 7:
                    Simple(info, writer);
                    break;
                default:
                    throw new FormatException($"A subscription doesn't send CBOR's major type {major}.");
            }
        }

        private void Simple(int info, Utf8JsonWriter writer)
        {
            switch (info)
            {
                case 20:
                    writer.WriteBooleanValue(false);
                    break;
                case 21:
                    writer.WriteBooleanValue(true);
                    break;
                case 22:
                case 23:
                    writer.WriteNullValue();
                    break;
                case 25:
                    writer.WriteNumberValue((double)BitConverter.UInt16BitsToHalf((ushort)Take(2)));
                    break;
                case 26:
                    writer.WriteNumberValue(BitConverter.UInt32BitsToSingle((uint)Take(4)));
                    break;
                case 27:
                    writer.WriteNumberValue(BitConverter.UInt64BitsToDouble((ulong)Take(8)));
                    break;
                case 31:
                    throw new FormatException("A subscription doesn't send an indefinite CBOR simple value.");
                default:
                    writer.WriteNumberValue(info);
                    break;
            }
        }

        // A text string, or an indefinite one in chunks joined together.
        private string Text(int info)
        {
            if (info != 31)
                return System.Text.Encoding.UTF8.GetString(Bytes(info));
            var text = new System.Text.StringBuilder();
            while (Peek() != 0xff)
                text.Append(Text(Next() & 0x1f));
            _at++;
            return text.ToString();
        }

        private ReadOnlySpan<byte> Bytes(int info)
        {
            if (info == 31)
                throw new FormatException("A subscription doesn't send an indefinite byte string.");
            var length = checked((int)Unsigned(info));
            var bytes = _bytes.Slice(_at, length);
            _at += length;
            return bytes;
        }

        private ulong Unsigned(int info) => info switch
        {
            < 24 => (ulong)info,
            24 => Take(1),
            25 => Take(2),
            26 => Take(4),
            27 => Take(8),
            _ => throw new FormatException("A subscription doesn't send an indefinite CBOR length."),
        };

        private byte Peek() => _bytes[_at];

        private byte Next() => _bytes[_at++];

        private ulong Take(int count)
        {
            ulong value = 0;
            for (var i = 0; i < count; i++)
                value = (value << 8) | _bytes[_at++];
            return value;
        }
    }
}

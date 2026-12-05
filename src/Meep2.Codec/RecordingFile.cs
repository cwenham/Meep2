using System.Buffers.Binary;
using System.Formats.Cbor;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Meep2.Codec;

/// <summary>
/// The layout of a recording file (record-replay.md, "The file"): eight bytes of magic, then blocks, each
/// <c>[kind: 1 byte][length: 4 bytes, big-endian][payload]</c>. The first block is the header; each after it is a
/// segment, until the closing block a recording gets when it's closed cleanly.
/// </summary>
internal static class RecordingFile
{
    /// <summary>The magic a recording starts with: 0x89, then "MEEPREC", as PNG's does, so it's never taken for text.</summary>
    public static ReadOnlySpan<byte> Magic => [0x89, (byte)'M', (byte)'E', (byte)'E', (byte)'P', (byte)'R', (byte)'E', (byte)'C'];

    /// <summary>The version of the file's layout.</summary>
    public const int Format = 1;

    public const byte HeaderBlock = 1;
    public const byte SegmentBlock = 2;
    public const byte EndBlock = 3;

    /// <summary>The bytes before a block's payload.</summary>
    public const int BlockHead = 5;

    // A segment's info map's keys.
    public const int InfoSequence = 0;
    public const int InfoFirst = 1;
    public const int InfoLast = 2;
    public const int InfoCount = 3;
    public const int InfoRawLength = 4;
    public const int InfoEmitters = 5;

    // The closing block's keys.
    public const int EndSegments = 0;
    public const int EndMessages = 1;
    public const int EndUnwritable = 2;
    public const int EndClosed = 3;

    /// <summary>Zstandard's level for segments: its default, quick to write on a Pi.</summary>
    public const int Quality = 3;

    /// <summary>The largest window a reader will decompress with: 128 MB, against a frame made to ask for more.</summary>
    public const int MaxWindowLog2 = 27;

    /// <summary>
    /// Opens the recording at <paramref name="path"/> to write to, readable by its owner only (Q431), with its folder
    /// made if it isn't there. A recording already there is continued: anything after its last whole block, left by a
    /// write that was cut short, is cut off first. A file that isn't a recording is refused, not written over.
    /// </summary>
    /// <exception cref="IOException">It isn't a recording, or can't be opened.</exception>
    public static FileStream OpenToWrite(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder && !Directory.Exists(folder))
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(folder);
            else
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = 64 * 1024,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(path, options);
        try
        {
            if (stream.Length > 0)
                stream.SetLength(WholeLength(stream, path));
            stream.Seek(0, SeekOrigin.End);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // How much of a recording is whole blocks, reading only each block's head.
    private static long WholeLength(FileStream stream, string path)
    {
        Span<byte> magic = stackalloc byte[Magic.Length];
        if (stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length || !magic.SequenceEqual(Magic))
            throw new IOException($"{path} is there already and isn't a Meep recording, so it won't be written over.");
        long whole = Magic.Length;
        Span<byte> head = stackalloc byte[BlockHead];
        while (true)
        {
            stream.Position = whole;
            if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
                return whole;
            var end = whole + BlockHead + BinaryPrimitives.ReadUInt32BigEndian(head[1..]);
            if (end > stream.Length)
                return whole;
            whole = end;
        }
    }

    public static void WriteBlock(Stream stream, byte kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> head = stackalloc byte[BlockHead];
        head[0] = kind;
        BinaryPrimitives.WriteUInt32BigEndian(head[1..], (uint)payload.Length);
        stream.Write(head);
        stream.Write(payload);
    }

    /// <summary>Compresses a segment as one Zstandard frame, with its length in the frame's header and a checksum at its end.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        using var encoder = new ZstandardEncoder(new ZstandardCompressionOptions { Quality = Quality, AppendChecksum = true });
        encoder.SetSourceLength(raw.Length);
        var frame = new byte[ZstandardEncoder.GetMaxCompressedLength(raw.Length)];
        var status = encoder.Compress(raw, frame, out _, out var written, isFinalBlock: true);
        if (status != System.Buffers.OperationStatus.Done)
            throw new InvalidOperationException($"A segment couldn't be compressed: {status}.");
        return frame[..written];
    }

    /// <summary>Decompresses a segment's frame, which must say it holds <paramref name="length"/> bytes, and hold them.</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> frame, int length, CodecLimits limits)
    {
        if (length < 0 || length > limits.MaxSegmentBytes)
            throw new RecordingFormatException($"A segment says it holds {length} bytes, more than the {limits.MaxSegmentBytes} a segment may.");
        if (!ZstandardDecoder.TryGetMaxDecompressedLength(frame, out var said) || said != length)
            throw new RecordingFormatException("A segment's frame doesn't hold what the segment says it does: it's been cut short or tampered with.");
        var raw = new byte[length];
        using var decoder = new ZstandardDecoder(new ZstandardDecompressionOptions { MaxWindowLog2 = MaxWindowLog2 });
        System.Buffers.OperationStatus status;
        int consumed, written;
        try
        {
            status = decoder.Decompress(frame, raw, out consumed, out written);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            throw new RecordingFormatException($"A segment's frame can't be decompressed: it's been cut short or tampered with ({exception.Message}).", exception);
        }
        if (status != System.Buffers.OperationStatus.Done || consumed != frame.Length || written != length)
            throw new RecordingFormatException("A segment's frame can't be decompressed whole: it's been cut short or tampered with.");
        return raw;
    }

    /// <summary>
    /// What a block's signature covers: a hash of the header, the block's kind, and its info and frame, so a segment can't
    /// be moved into another recording, or its info changed, without the signature failing.
    /// </summary>
    public static byte[] Signed(ReadOnlySpan<byte> headerHash, byte kind, ReadOnlySpan<byte> info, ReadOnlySpan<byte> frame)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(headerHash);
        hash.AppendData([kind]);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)info.Length);
        hash.AppendData(length);
        hash.AppendData(info);
        hash.AppendData(frame);
        return hash.GetHashAndReset();
    }

    public static void WriteTicks(CborWriter writer, DateTime? time)
    {
        if (time is { } value)
            writer.WriteInt64(value.ToUniversalTime().Ticks);
        else
            writer.WriteNull();
    }

    public static DateTime ReadTime(CborReader reader)
    {
        var ticks = reader.ReadInt64();
        if (ticks is < 0 or > 3155378975999999999)
            throw new RecordingFormatException("A time in the recording is out of range.");
        return new DateTime(ticks, DateTimeKind.Utc);
    }
}

/// <summary>
/// What a recording says about itself, in its first block: what recorded it and how, so a replay can find the modules
/// it stands in for (Q435) and say what was left out.
/// </summary>
public sealed record RecordingHeader
{
    /// <summary>The version of Meep that wrote it.</summary>
    public string MeepVersion { get; init; } = "";

    /// <summary>The ID of the daemon it was recorded on, if it was recorded on one.</summary>
    public string? Daemon { get; init; }

    /// <summary>The name of the pipeline that was recorded, if it has one.</summary>
    public string? Pipeline { get; init; }

    /// <summary>The text of the pipeline that was recorded, which <c>meep run --replay</c> matches modules against.</summary>
    public string? PipelineText { get; init; }

    /// <summary>The module that recorded it, as the pipeline numbers and names it.</summary>
    public RecordedModule? Recorder { get; init; }

    /// <summary>When recording started.</summary>
    public DateTime Started { get; init; }

    /// <summary>The longest text or bytes recorded whole (<c>bodies=</c>).</summary>
    public long Bodies { get; init; }

    /// <summary>How much of each message's family was recorded with content.</summary>
    public FamilyRule Family { get; init; }

    /// <summary>The keys whose values were left out (<c>redact=</c>).</summary>
    public IReadOnlyList<string> Redacted { get; init; } = [];

    /// <summary>The names the pipeline read with <c>fam.X</c>, whose ancestors were recorded with content.</summary>
    public IReadOnlyList<string> FamNames { get; init; } = [];

    /// <summary>The public key its segments are signed with, in OpenSSH's form, or null if it isn't signed.</summary>
    public string? SigningKey { get; init; }

    internal byte[] Encode()
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartMap(null);
        writer.WriteTextString("format");
        writer.WriteInt32(RecordingFile.Format);
        writer.WriteTextString("meep");
        writer.WriteTextString(MeepVersion);
        Text(writer, "daemon", Daemon);
        Text(writer, "pipeline", Pipeline);
        Text(writer, "text", PipelineText);
        if (Recorder is { } recorder)
        {
            writer.WriteTextString("recorder");
            writer.WriteStartArray(4);
            writer.WriteInt32(recorder.Number);
            writer.WriteTextString(recorder.Verb);
            TextOrNull(writer, recorder.Name);
            TextOrNull(writer, recorder.Inflection);
            writer.WriteEndArray();
        }
        writer.WriteTextString("started");
        writer.WriteInt64(Started.ToUniversalTime().Ticks);
        writer.WriteTextString("bodies");
        writer.WriteInt64(Bodies);
        writer.WriteTextString("family");
        writer.WriteTextString(Family.ToString());
        List(writer, "redacted", Redacted);
        List(writer, "fam", FamNames);
        Text(writer, "key", SigningKey);
        writer.WriteEndMap();
        return writer.Encode();
    }

    internal static RecordingHeader Decode(ReadOnlyMemory<byte> payload, CodecLimits limits)
    {
        var reader = new CborReader(payload, CborConformanceMode.Lax);
        var header = new RecordingHeader();
        reader.ReadStartMap();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            switch (reader.ReadTextString())
            {
                case "format":
                    if (reader.ReadInt32() is var format && format != RecordingFile.Format)
                        throw new RecordingFormatException($"The recording is in format {format}, which this Meep doesn't read (it reads {RecordingFile.Format}).");
                    break;
                case "meep":
                    header = header with { MeepVersion = reader.ReadTextString() };
                    break;
                case "daemon":
                    header = header with { Daemon = ReadTextOrNull(reader) };
                    break;
                case "pipeline":
                    header = header with { Pipeline = ReadTextOrNull(reader) };
                    break;
                case "text":
                    header = header with { PipelineText = ReadTextOrNull(reader) };
                    break;
                case "recorder":
                    reader.ReadStartArray();
                    header = header with { Recorder = new RecordedModule(reader.ReadInt32(), reader.ReadTextString(), ReadTextOrNull(reader), ReadTextOrNull(reader)) };
                    reader.ReadEndArray();
                    break;
                case "started":
                    header = header with { Started = RecordingFile.ReadTime(reader) };
                    break;
                case "bodies":
                    header = header with { Bodies = reader.ReadInt64() };
                    break;
                case "family":
                    header = header with { Family = Enum.TryParse<FamilyRule>(reader.ReadTextString(), out var family) ? family : FamilyRule.Named };
                    break;
                case "redacted":
                    header = header with { Redacted = ReadList(reader, limits) };
                    break;
                case "fam":
                    header = header with { FamNames = ReadList(reader, limits) };
                    break;
                case "key":
                    header = header with { SigningKey = ReadTextOrNull(reader) };
                    break;
                default:
                    reader.SkipValue(); // a key from a later format
                    break;
            }
        }
        reader.ReadEndMap();
        return header;
    }

    private static void Text(CborWriter writer, string key, string? value)
    {
        if (value is null)
            return;
        writer.WriteTextString(key);
        writer.WriteTextString(value);
    }

    private static void TextOrNull(CborWriter writer, string? value)
    {
        if (value is null)
            writer.WriteNull();
        else
            writer.WriteTextString(value);
    }

    private static void List(CborWriter writer, string key, IReadOnlyList<string> values)
    {
        writer.WriteTextString(key);
        writer.WriteStartArray(values.Count);
        foreach (var value in values)
            writer.WriteTextString(value);
        writer.WriteEndArray();
    }

    internal static string? ReadTextOrNull(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadTextString();
        reader.ReadNull();
        return null;
    }

    private static string[] ReadList(CborReader reader, CodecLimits limits)
    {
        var count = reader.ReadStartArray();
        if (count is not { } length || length < 0 || length > limits.MaxItems)
            throw new RecordingFormatException("A list in the recording's header has no length, or too long a one.");
        var values = new string[length];
        for (var i = 0; i < length; i++)
            values[i] = reader.ReadTextString();
        reader.ReadEndArray();
        return values;
    }
}


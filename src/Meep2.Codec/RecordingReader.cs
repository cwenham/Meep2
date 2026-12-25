using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Security.Cryptography;
using Meep2.SDK.Modules;
using Meep2.Security;

namespace Meep2.Codec;

/// <summary>
/// Reads a recording from a stream: its header at once, then its segments one at a time, each decompressed and made
/// into messages only when asked, so a replay can pass over segments outside <c>from=</c> and <c>to=</c>.
/// </summary>
/// <remarks>
/// <para>
/// A file can hold several runs, one after another, each with its own header: <c>Record</c> adds one when it opens a
/// file that's already there, as when a pipeline restarts on the day its path names. Each segment says which run's
/// header it came under, since a pipeline changed between runs numbers its modules differently.
/// </para>
/// <para>
/// Every length and number is checked against <see cref="CodecLimits"/>, and every segment against the checksum in its
/// frame and the counts in its info, and in a signed run its signature, so a file cut short or tampered with fails
/// with a <see cref="RecordingFormatException"/> saying where. A recording that ends after a whole segment but without its
/// closing block wasn't closed cleanly, such as when its daemon stopped: its segments read as usual, and
/// <see cref="End"/> stays null.
/// </para>
/// </remarks>
public sealed class RecordingReader : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly CodecLimits _baseLimits;
    private CodecLimits _limits;
    private RecordingHeader _run;
    private byte[] _headerHash;
    private PublicKey? _signingKey;
    private long _position;
    private long _sequence;
    private bool _reading;

    private RecordingReader(Stream stream, bool leaveOpen, CodecLimits limits, RecordingHeader header, byte[] headerHash, long position)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _baseLimits = limits;
        _limits = limits.ForBodies(header.Bodies);
        Header = _run = header;
        _headerHash = headerHash;
        _signingKey = RecordingSignature.KeyOf(header);
        _position = position;
    }

    /// <summary>What the recording says about itself: its first run's header.</summary>
    public RecordingHeader Header { get; }

    /// <summary>
    /// What the closing block of the run read last says, once it's been read; null before then, or if that run wasn't
    /// closed cleanly.
    /// </summary>
    public RecordingEnd? End { get; private set; }

    /// <summary>How many runs have been read so far: 1, and one more for each header after the first.</summary>
    public int Runs { get; private set; } = 1;

    /// <summary>The limits the run read last is read with: the ones given, raised for its <c>bodies=</c>.</summary>
    public CodecLimits Limits => _limits;

    /// <summary>Opens a recording, reading its header.</summary>
    /// <exception cref="RecordingFormatException">It isn't a recording, or its header can't be read.</exception>
    public static RecordingReader Open(Stream stream, CodecLimits? limits = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        limits ??= CodecLimits.Default;
        Span<byte> magic = stackalloc byte[RecordingFile.Magic.Length];
        if (stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length || !magic.SequenceEqual(RecordingFile.Magic))
            throw new RecordingFormatException("It isn't a Meep recording: it doesn't start as one does.");
        var position = (long)magic.Length;
        var (kind, payload) = ReadBlock(stream, limits, ref position)
            ?? throw new RecordingFormatException("The recording has no header: it's been cut short.");
        if (kind != RecordingFile.HeaderBlock)
            throw new RecordingFormatException("The recording doesn't start with its header.");
        return new RecordingReader(stream, leaveOpen, limits, DecodeHeader(payload, limits), SHA256.HashData(payload), position);
    }

    /// <summary>Opens the recording at <paramref name="path"/>.</summary>
    public static RecordingReader Open(string path, CodecLimits? limits = null)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        try
        {
            return Open(stream, limits);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>The recording's segments, in order, read as they're asked for. Can be enumerated once.</summary>
    /// <exception cref="RecordingFormatException">The recording's been cut short or tampered with after the segments read so far.</exception>
    public IEnumerable<RecordedSegment> ReadSegments()
    {
        if (_reading)
            throw new InvalidOperationException("A recording's segments can be read once.");
        _reading = true;
        return Segments();
    }

    private IEnumerable<RecordedSegment> Segments()
    {
        while (true)
        {
            var start = _position;
            if (ReadBlock(_stream, _limits, ref _position) is not { } block)
                break;
            var (kind, payload) = block;
            if (End is not null && kind != RecordingFile.HeaderBlock)
                throw new RecordingFormatException($"The recording goes on after its closing block, at byte {_position}: it's been tampered with.");
            switch (kind)
            {
                case RecordingFile.HeaderBlock:
                    // Another run, as when Record opened the file again.
                    _run = DecodeHeader(payload, _baseLimits);
                    _headerHash = SHA256.HashData(payload);
                    _signingKey = RecordingSignature.KeyOf(_run);
                    _limits = _baseLimits.ForBodies(_run.Bodies);
                    _sequence = 0;
                    End = null;
                    Runs++;
                    break;
                case RecordingFile.SegmentBlock:
                    yield return ReadSegment(payload, start);
                    break;
                case RecordingFile.EndBlock:
                    End = ReadEnd(payload);
                    break;
                default:
                    break; // a block from a later format
            }
        }
    }

    /// <summary>Closes the stream, unless it was opened to be left open.</summary>
    public void Dispose()
    {
        if (!_leaveOpen)
            _stream.Dispose();
    }

    private static RecordingHeader DecodeHeader(byte[] payload, CodecLimits limits)
    {
        try
        {
            return RecordingHeader.Decode(payload, limits);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"The recording's header can't be read: {exception.Message}", exception);
        }
    }

    private RecordedSegment ReadSegment(byte[] payload, long at)
    {
        try
        {
            var block = new CborReader(payload, CborConformanceMode.Lax);
            block.ReadStartArray();
            var info = block.ReadByteString();
            var frame = block.ReadByteString();
            var signature = ReadSignature(block);
            block.ReadEndArray();

            var reader = new CborReader(info, CborConformanceMode.Lax);
            long sequence = -1;
            DateTime? first = null, last = null;
            int count = -1, rawLength = -1;
            var emitters = new List<RecordedModule>();
            reader.ReadStartMap();
            while (reader.PeekState() != CborReaderState.EndMap)
            {
                switch (reader.ReadInt32())
                {
                    case RecordingFile.InfoSequence:
                        sequence = reader.ReadInt64();
                        break;
                    case RecordingFile.InfoFirst:
                        first = RecordingFile.ReadTime(reader);
                        break;
                    case RecordingFile.InfoLast:
                        last = RecordingFile.ReadTime(reader);
                        break;
                    case RecordingFile.InfoCount:
                        count = reader.ReadInt32();
                        break;
                    case RecordingFile.InfoRawLength:
                        rawLength = reader.ReadInt32();
                        break;
                    case RecordingFile.InfoEmitters:
                        var length = reader.ReadStartArray();
                        if (length is not { } emitterCount || emitterCount > _limits.MaxItems)
                            throw new RecordingFormatException($"A segment at byte {at} lists too many modules.");
                        for (var i = 0; i < emitterCount; i++)
                        {
                            reader.ReadStartArray();
                            emitters.Add(new RecordedModule(reader.ReadInt32(), reader.ReadTextString(),
                                RecordingHeader.ReadTextOrNull(reader), RecordingHeader.ReadTextOrNull(reader)));
                            reader.ReadEndArray();
                        }
                        reader.ReadEndArray();
                        break;
                    default:
                        reader.SkipValue();
                        break;
                }
            }
            reader.ReadEndMap();
            if (sequence != _sequence)
                throw new RecordingFormatException($"The segment at byte {at} is number {sequence}, where {_sequence} belongs: segments have been taken out or moved.");
            if (count < 0 || rawLength < 0 || first is null || last is null)
                throw new RecordingFormatException($"The segment at byte {at} doesn't say what it holds.");
            var signed = RecordingFile.Signed(_headerHash, RecordingFile.SegmentBlock, info, frame);
            if (RecordingSignature.WhyNot(_signingKey, signature, signed) is { } unsigned)
                throw new RecordingFormatException($"The segment at byte {at} {unsigned}.");
            _sequence++;
            return new RecordedSegment(_limits, _run, sequence, first.Value, last.Value, count, rawLength, emitters, frame, info, signature, signed, at) { Run = Runs };
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"The segment at byte {at} can't be read: {exception.Message}", exception);
        }
    }

    private RecordingEnd ReadEnd(byte[] payload)
    {
        try
        {
            var block = new CborReader(payload, CborConformanceMode.Lax);
            block.ReadStartArray();
            var bytes = block.ReadByteString();
            var signature = ReadSignature(block);
            block.ReadEndArray();
            var reader = new CborReader(bytes, CborConformanceMode.Lax);
            long segments = 0, messages = 0, unwritable = 0;
            DateTime closed = default;
            reader.ReadStartMap();
            while (reader.PeekState() != CborReaderState.EndMap)
            {
                switch (reader.ReadInt32())
                {
                    case RecordingFile.EndSegments:
                        segments = reader.ReadInt64();
                        break;
                    case RecordingFile.EndMessages:
                        messages = reader.ReadInt64();
                        break;
                    case RecordingFile.EndUnwritable:
                        unwritable = reader.ReadInt64();
                        break;
                    case RecordingFile.EndClosed:
                        closed = RecordingFile.ReadTime(reader);
                        break;
                    default:
                        reader.SkipValue();
                        break;
                }
            }
            reader.ReadEndMap();
            if (segments != _sequence)
                throw new RecordingFormatException($"The recording says it holds {segments} segments, but holds {_sequence}: segments have been taken out.");
            var signed = RecordingFile.Signed(_headerHash, RecordingFile.EndBlock, bytes, []);
            if (RecordingSignature.WhyNot(_signingKey, signature, signed) is { } unsigned)
                throw new RecordingFormatException($"The recording's closing block {unsigned}.");
            return new RecordingEnd(segments, messages, unwritable, closed, signature, signed);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"The recording's closing block can't be read: {exception.Message}", exception);
        }
    }

    private static byte[]? ReadSignature(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadByteString();
        reader.ReadNull();
        return null;
    }

    // The next block, or null at the end of the stream.
    internal static (byte Kind, byte[] Payload)? ReadBlock(Stream stream, CodecLimits limits, ref long position)
    {
        Span<byte> head = stackalloc byte[RecordingFile.BlockHead];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read == 0)
            return null;
        if (read < head.Length)
            throw new RecordingFormatException($"The recording is cut short at byte {position + read}, in the middle of a block.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(head[1..]);
        if (length > (uint)limits.MaxBlockBytes)
            throw new RecordingFormatException($"The block at byte {position} says it's {length} bytes, more than the {limits.MaxBlockBytes} a block may be.");
        var payload = new byte[length];
        read = stream.ReadAtLeast(payload, payload.Length, throwOnEndOfStream: false);
        if (read < payload.Length)
            throw new RecordingFormatException($"The recording is cut short at byte {position + head.Length + read}, in the middle of a block.");
        position += head.Length + length;
        return (head[0], payload);
    }
}

/// <summary>
/// A segment of a recording, read but not yet decompressed: what its info says, so a replay can pass over it, and its
/// frame, made into messages by <see cref="Read"/>.
/// </summary>
public sealed class RecordedSegment
{
    private readonly CodecLimits _limits;
    private readonly byte[] _frame;

    internal RecordedSegment(CodecLimits limits, RecordingHeader header, long sequence, DateTime first, DateTime last, int count, int rawLength,
        IReadOnlyList<RecordedModule> emitters, byte[] frame, byte[] info, byte[]? signature, byte[] signed, long position)
    {
        _limits = limits;
        Header = header;
        Sequence = sequence;
        First = first;
        Last = last;
        Count = count;
        RawLength = rawLength;
        Emitters = emitters;
        _frame = frame;
        Info = info;
        Signature = signature;
        Signed = signed;
        Position = position;
    }

    /// <summary>The header of the run it belongs to, whose pipeline text its emitters are numbered by.</summary>
    public RecordingHeader Header { get; }

    /// <summary>Which run in the file it belongs to, counting from 1.</summary>
    public int Run { get; init; } = 1;

    /// <summary>Its number in its run, counting from 0.</summary>
    public long Sequence { get; }

    /// <summary>When the first message recorded in it was made.</summary>
    public DateTime First { get; }

    /// <summary>When the last message recorded in it was made.</summary>
    public DateTime Last { get; }

    /// <summary>How many messages were recorded in it.</summary>
    public int Count { get; }

    /// <summary>How many bytes it holds once decompressed.</summary>
    public int RawLength { get; }

    /// <summary>How many bytes it takes in the file, compressed.</summary>
    public int CompressedLength => _frame.Length;

    /// <summary>The modules whose messages were recorded in it.</summary>
    public IReadOnlyList<RecordedModule> Emitters { get; }

    /// <summary>Where it starts in the file.</summary>
    public long Position { get; }

    /// <summary>Its signature, or null if the recording isn't signed.</summary>
    public byte[]? Signature { get; }

    /// <summary>What its signature covers: a hash of the recording's header, and its info and frame.</summary>
    public byte[] Signed { get; }

    internal byte[] Info { get; }

    /// <summary>The messages it recorded, each with its family, made as <paramref name="options"/> say.</summary>
    /// <exception cref="RecordingFormatException">It's been cut short or tampered with.</exception>
    public ReadSegment Read(BuildOptions? options = null) =>
        MessageBuilder.Build(Decode(), (options ?? BuildOptions.Default) with { Origin = new ModuleOrigin(OriginKind.Recording, Header.Daemon, Header.Pipeline) });

    /// <summary>It decompressed and decoded, before its entries are made into messages.</summary>
    internal Segment Decode()
    {
        var raw = RecordingFile.Decompress(_frame, RawLength, _limits);
        Segment segment;
        try
        {
            segment = SegmentReader.Read(raw, _limits);
        }
        catch (RecordingFormatException exception)
        {
            throw new RecordingFormatException($"The segment at byte {Position} can't be read: {exception.Message}", exception);
        }
        var recorded = segment.Entries.Count(e => e.IsRecorded);
        if (recorded != Count)
            throw new RecordingFormatException($"The segment at byte {Position} says it holds {Count} messages, but holds {recorded}: it's been tampered with.");
        return segment;
    }
}

/// <summary>What a recording's closing block says: how much it holds, and when it was closed.</summary>
/// <param name="Segments">How many segments it holds.</param>
/// <param name="Messages">How many messages were recorded.</param>
/// <param name="Unwritable">How many of those couldn't be written, and were written as stubs with the reason.</param>
/// <param name="Closed">When it was closed.</param>
/// <param name="Signature">The closing block's signature, or null if the recording isn't signed.</param>
/// <param name="Signed">What the signature covers.</param>
public sealed record RecordingEnd(long Segments, long Messages, long Unwritable, DateTime Closed, byte[]? Signature, byte[] Signed);

using System.Buffers;
using System.Buffers.Binary;
using System.Formats.Cbor;
using System.IO.Compression;
using Meep2.SDK.Messages;

namespace Meep2.Codec;

/// <summary>
/// A frame on a meep:// connection, after its handshake (meep-transport.md, "Frames"): each is a CBOR array whose first
/// item says its kind. Frames are written one after another into the connection's Zstandard stream, each after its
/// length as four bytes, big-endian.
/// </summary>
public abstract record PeerFrame
{
    // The kinds of frame. A receiver closes a connection that sends one it doesn't know. 3 and 4 are kept for a ping
    // and its pong, which will measure the clock offset (meep-transport.md, "Time across machines").
    private protected const int MessagesKind = 1;
    private protected const int AckKind = 2;
    private protected const int CloseKind = 5;
    private protected const int RaftKind = 6;
    private protected const int MachineKind = 7;
    private protected const int StandbyKind = 8;

    /// <summary>Writes the frame as CBOR.</summary>
    public abstract void WriteTo(CborWriter writer);

    /// <summary>Reads one frame.</summary>
    /// <exception cref="RecordingFormatException">It isn't a frame this version knows.</exception>
    public static PeerFrame Read(ReadOnlyMemory<byte> cbor)
    {
        var reader = new CborReader(cbor, CborConformanceMode.Lax);
        try
        {
            var count = reader.ReadStartArray() ?? throw new RecordingFormatException("A frame's array has no length.");
            var kind = reader.ReadInt32();
            PeerFrame frame = (kind, count) switch
            {
                (MessagesKind, 5) => new MessagesFrame(reader.ReadInt32(), reader.ReadInt64(), ReadSent(reader), reader.ReadByteString()),
                (AckKind, 4) => new AckFrame(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32()),
                (CloseKind, 2) => new CloseFrame(reader.ReadTextString()),
                (RaftKind, 7) => new RaftFrame(reader.ReadTextString(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadByteString(), reader.ReadTextString()),
                (MachineKind, 3) => new MachineFrame(reader.ReadTextString(), reader.ReadByteString()),
                (StandbyKind, 6) => new StandbyFrame(reader.ReadTextString(), reader.ReadTextString(), reader.ReadInt64(), (StandbyFrameKind)reader.ReadInt32(), reader.ReadByteString()),
                _ => throw new RecordingFormatException($"A frame of kind {kind}, with {count} items, isn't one this version of Meep knows."),
            };
            reader.ReadEndArray();
            return frame;
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"A frame can't be read: {exception.Message}", exception);
        }
    }

    // A frame's Sent: the sender's clock, or null for deadlines read as times on the receiver's clock.
    private static DateTime? ReadSent(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return DateTime.UnixEpoch.AddTicks(reader.ReadInt64());
        reader.ReadNull();
        return null;
    }

    // Starts a frame of a kind, with its count of items, the kind included.
    private protected static void Start(CborWriter writer, int kind, int count)
    {
        writer.WriteStartArray(count);
        writer.WriteInt32(kind);
    }
}

/// <summary>Messages, from the sender: a segment holding one or more, numbered from <see cref="First"/>.</summary>
/// <param name="Channel">The channel they're on: 0 until connections carry more than one (Q461).</param>
/// <param name="First">The sequence number of the first message in the segment; each after it is one more.</param>
/// <param name="Sent">
/// The sender's clock, in UTC, when it wrote the segment, so deadlines travel as the time they had left (Q462); or null,
/// so the receiver reads them as times on its own clock.
/// </param>
/// <param name="Segment">The messages, as <see cref="PeerMessages.Write"/> wrote them.</param>
public sealed record MessagesFrame(int Channel, long First, DateTime? Sent, ReadOnlyMemory<byte> Segment) : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, MessagesKind, 5);
        writer.WriteInt32(Channel);
        writer.WriteInt64(First);
        if (Sent is { } sent)
            writer.WriteInt64((sent.ToUniversalTime() - DateTime.UnixEpoch).Ticks);
        else
            writer.WriteNull();
        writer.WriteByteString(Segment.Span);
        writer.WriteEndArray();
    }
}

/// <summary>An acknowledgement, from the receiver: every message up to <see cref="Through"/> is taken.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Through">The highest sequence number taken.</param>
/// <param name="Window">How many messages past <see cref="Through"/> the receiver will take.</param>
public sealed record AckFrame(int Channel, long Through, int Window) : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, AckKind, 4);
        writer.WriteInt32(Channel);
        writer.WriteInt64(Through);
        writer.WriteInt32(Window);
        writer.WriteEndArray();
    }
}

/// <summary>Why a connection is closing, from either end.</summary>
public sealed record CloseFrame(string Why) : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, CloseKind, 2);
        writer.WriteTextString(Why);
        writer.WriteEndArray();
    }
}

/// <summary>
/// Raft's messages for one group, between two daemons' <c>@raft</c> inboxes (raft.md, "Over meep://"), with the clock
/// stamps that measure how far apart the two daemons' clocks are.
/// </summary>
/// <param name="Group">The group's ID, so a daemon drops what's meant for another group.</param>
/// <param name="Sent">The sender's clock as it sent this, in Unix milliseconds.</param>
/// <param name="Echo">The <paramref name="Sent"/> of the last frame the sender had from this end, or 0.</param>
/// <param name="Held">Milliseconds between that frame arriving and this one leaving, which a round trip leaves out.</param>
/// <param name="Batch">The messages, in CBOR, as Raft's host writes them.</param>
/// <param name="Reply">
/// The sender's own <c>@raft</c> address, so a daemon just invited, which doesn't yet have the configuration that says
/// where the leader is, can answer it.
/// </param>
public sealed record RaftFrame(string Group, long Sent, long Echo, long Held, ReadOnlyMemory<byte> Batch, string Reply = "") : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, RaftKind, 7);
        writer.WriteTextString(Group);
        writer.WriteInt64(Sent);
        writer.WriteInt64(Echo);
        writer.WriteInt64(Held);
        writer.WriteByteString(Batch.Span);
        writer.WriteTextString(Reply);
        writer.WriteEndArray();
    }
}

/// <summary>
/// One direction of a meep:// connection's Zstandard stream (Q413): frames in, and bytes to send out, flushed after
/// each call, so the other end can read them at once. The stream's window remembers earlier frames, so a frame like
/// the last costs a few bytes. Not safe to use from more than one thread at once.
/// </summary>
public sealed class PeerPacker : IDisposable
{
    private readonly ZstandardEncoder _encoder = new(new ZstandardCompressionOptions { Quality = RecordingFile.Quality, WindowLog2 = PeerUnpacker.WindowLog2 });
    private readonly ArrayBufferWriter<byte> _raw = new(16 * 1024);
    private readonly CborWriter _cbor = new(CborConformanceMode.Lax);

    /// <summary>The bytes written into the stream so far, before compression.</summary>
    public long RawBytes { get; private set; }

    /// <summary>Compresses <paramref name="frames"/>, each after its length, and flushes, giving the bytes to send.</summary>
    public byte[] Pack(params IEnumerable<PeerFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        _raw.ResetWrittenCount();
        foreach (var frame in frames)
        {
            _cbor.Reset();
            frame.WriteTo(_cbor);
            var length = _cbor.BytesWritten;
            BinaryPrimitives.WriteUInt32BigEndian(_raw.GetSpan(4), (uint)length);
            _raw.Advance(4);
            _cbor.Encode(_raw.GetSpan(length));
            _raw.Advance(length);
        }
        RawBytes += _raw.WrittenCount;
        var output = new ArrayBufferWriter<byte>((int)Math.Min(ZstandardEncoder.GetMaxCompressedLength(_raw.WrittenCount) + 64, int.MaxValue));
        var source = _raw.WrittenSpan;
        while (true)
        {
            var status = _encoder.Compress(source, output.GetSpan(Math.Max(1024, source.Length / 2)), out var consumed, out var written, isFinalBlock: false);
            output.Advance(written);
            source = source[consumed..];
            if (status == OperationStatus.Done && source.IsEmpty)
                break;
            if (status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall))
                throw new InvalidOperationException($"Frames couldn't be compressed: {status}.");
        }
        while (true)
        {
            var status = _encoder.Flush(output.GetSpan(1024), out var written);
            output.Advance(written);
            if (status == OperationStatus.Done)
                break;
            if (status != OperationStatus.DestinationTooSmall)
                throw new InvalidOperationException($"Frames couldn't be flushed: {status}.");
        }
        return output.WrittenSpan.ToArray();
    }

    /// <inheritdoc/>
    public void Dispose() => _encoder.Dispose();
}

/// <summary>
/// The other direction of a meep:// connection's Zstandard stream: bytes as they arrive, and the frames they finish.
/// Holds each frame to <see cref="MaxFrameBytes"/> before it's read, against a peer that sends one made to fill memory.
/// Not safe to use from more than one thread at once.
/// </summary>
/// <param name="maxFrameBytes">The longest frame it takes, decompressed: 16 MB unless set.</param>
public sealed class PeerUnpacker(int maxFrameBytes = PeerUnpacker.DefaultMaxFrameBytes) : IDisposable
{
    /// <summary>The longest frame taken unless set: 16 MB (meep-transport.md, "Limits").</summary>
    public const int DefaultMaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>The compression window both ends use: 8 MB, enough to remember many frames, small enough for a Pi Zero.</summary>
    internal const int WindowLog2 = 23;

    private readonly ZstandardDecoder _decoder = new(new ZstandardDecompressionOptions { MaxWindowLog2 = WindowLog2 });
    private byte[] _pending = new byte[64 * 1024];
    private int _held;

    /// <summary>The longest frame it takes.</summary>
    public int MaxFrameBytes => maxFrameBytes;

    /// <summary>The frames <paramref name="chunk"/> finishes, in order.</summary>
    /// <exception cref="RecordingFormatException">The bytes aren't a stream of frames, or a frame is longer than <see cref="MaxFrameBytes"/>.</exception>
    public IReadOnlyList<PeerFrame> Unpack(ReadOnlySpan<byte> chunk)
    {
        while (!chunk.IsEmpty)
        {
            if (_held == _pending.Length)
                Grow();
            OperationStatus status;
            int consumed, written;
            try
            {
                status = _decoder.Decompress(chunk, _pending.AsSpan(_held), out consumed, out written);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                throw new RecordingFormatException($"The connection's stream can't be decompressed: {exception.Message}", exception);
            }
            _held += written;
            chunk = chunk[consumed..];
            if (status is OperationStatus.InvalidData)
                throw new RecordingFormatException("The connection's stream can't be decompressed: it isn't Zstandard, or it's been tampered with.");
            if (status == OperationStatus.Done && chunk.IsEmpty)
                break;
            if (consumed == 0 && written == 0 && status != OperationStatus.DestinationTooSmall)
                break; // it needs more than this chunk
        }
        // A flushed chunk may still leave output in the decoder for a full buffer: take it.
        while (true)
        {
            if (_held == _pending.Length)
                Grow();
            var status = _decoder.Decompress([], _pending.AsSpan(_held), out _, out var more);
            _held += more;
            if (more == 0 || status != OperationStatus.DestinationTooSmall)
                break;
        }
        return Frames();
    }

    // The frames held whole, taken out of what's held.
    private List<PeerFrame> Frames()
    {
        var frames = new List<PeerFrame>();
        var at = 0;
        while (_held - at >= 4)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(_pending.AsSpan(at));
            if (length > maxFrameBytes)
                throw new RecordingFormatException($"A frame of {length} bytes is longer than the {maxFrameBytes} this end takes.");
            if (_held - at - 4 < length)
                break;
            frames.Add(PeerFrame.Read(_pending.AsMemory(at + 4, (int)length).ToArray()));
            at += 4 + (int)length;
        }
        if (at > 0)
        {
            Array.Copy(_pending, at, _pending, 0, _held - at);
            _held -= at;
        }
        return frames;
    }

    private void Grow()
    {
        var limit = maxFrameBytes + 4L;
        if (_pending.Length >= limit)
            throw new RecordingFormatException($"A frame is longer than the {maxFrameBytes} bytes this end takes.");
        Array.Resize(ref _pending, (int)Math.Min(limit, _pending.Length * 2L));
    }

    /// <inheritdoc/>
    public void Dispose() => _decoder.Dispose();
}

/// <summary>
/// A request between two members of a Raft group, on the same connections as Raft's own messages: a member asking the
/// leader to move a machine for it, or the leader's answer (change-check.md, Q558).
/// </summary>
/// <param name="Group">The group's ID, so a daemon drops what's meant for another group.</param>
/// <param name="Body">The request or answer, as <c>MachineCodec</c> writes it.</param>
public sealed record MachineFrame(string Group, ReadOnlyMemory<byte> Body) : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, MachineKind, 3);
        writer.WriteTextString(Group);
        writer.WriteByteString(Body.Span);
        writer.WriteEndArray();
    }
}

/// <summary>What a <see cref="StandbyFrame"/> is for (standby.md, "What a frame is on the wire").</summary>
public enum StandbyFrameKind
{
    /// <summary>From a follower: the pipeline it follows, and where it's up to.</summary>
    Follow = 1,

    /// <summary>From the leader: part of a snapshot, its header first.</summary>
    Snapshot = 2,

    /// <summary>From the leader: a frame of the pipeline's state, as its log holds it.</summary>
    Frame = 3,

    /// <summary>From a follower: the last frame it has applied.</summary>
    Ack = 4,

    /// <summary>From a follower: it knows of a newer term than the leader's, so it refuses the leader's frames (Q570).</summary>
    Fenced = 5,

    /// <summary>From the daemon followed: it can't be followed now, and why.</summary>
    NotActive = 6,
}

/// <summary>
/// A pipeline's state between a standby leader and a follower (standby.md), on a connection to the leader's
/// <c>@standby</c>. Every frame carries the sender's term, which is the fence (Q570).
/// </summary>
/// <param name="Group">The Raft group's ID, so a daemon drops what's meant for another group.</param>
/// <param name="Pipeline">The pipeline whose state it is.</param>
/// <param name="Term">The sender's term, as Raft has it.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Body">Its body, in CBOR, as the daemon's standby writes it.</param>
public sealed record StandbyFrame(string Group, string Pipeline, long Term, StandbyFrameKind Kind, ReadOnlyMemory<byte> Body) : PeerFrame
{
    /// <inheritdoc/>
    public override void WriteTo(CborWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Start(writer, StandbyKind, 6);
        writer.WriteTextString(Group);
        writer.WriteTextString(Pipeline);
        writer.WriteInt64(Term);
        writer.WriteInt32((int)Kind);
        writer.WriteByteString(Body.Span);
        writer.WriteEndArray();
    }
}

/// <summary>Messages as a frame carries them: a segment of the codec, written and read as a recording's are.</summary>
public static class PeerMessages
{
    /// <summary>A segment holding <paramref name="messages"/>, each with as much of its family as <paramref name="options"/> say.</summary>
    public static byte[] Write(IEnumerable<Message> messages, WriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        // A few messages, as a frame or a saved state's entry holds, take far less than a recording's segment.
        var segment = new SegmentWriter(options, messages.TryGetNonEnumeratedCount(out var count) && count <= 4 ? 1024 : 64 * 1024);
        foreach (var message in messages)
            segment.Add(message);
        return segment.Finish();
    }

    /// <summary>The messages a segment holds, each with its family.</summary>
    /// <exception cref="RecordingFormatException">It isn't a segment, or it's past <paramref name="limits"/>.</exception>
    public static ReadSegment Read(ReadOnlyMemory<byte> segment, CodecLimits limits, BuildOptions options) =>
        MessageBuilder.Build(SegmentReader.Read(segment, limits), options);
}

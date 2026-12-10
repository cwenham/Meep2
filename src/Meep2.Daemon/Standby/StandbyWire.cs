using System.Formats.Cbor;
using Meep2.Codec;

namespace Meep2.Daemon.Standby;

/// <summary>The bodies of <see cref="StandbyFrame"/>s, in CBOR (standby.md, "What a frame is on the wire").</summary>
internal static class StandbyWire
{
    /// <summary>The most a part of a snapshot holds, unless one container is bigger.</summary>
    public const int SnapshotPart = 1024 * 1024;

    /// <summary>A position in a pipeline's state: the epoch and sequence number of a frame. For <c>follow</c> and <c>ack</c>.</summary>
    public static byte[] Position(long epoch, long sequence)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteStartArray(2);
        w.WriteInt64(epoch);
        w.WriteInt64(sequence);
        w.WriteEndArray();
        return w.Encode();
    }

    /// <exception cref="RecordingFormatException">It isn't one.</exception>
    public static (long Epoch, long Sequence) ReadPosition(ReadOnlyMemory<byte> body) => Read(body, r =>
    {
        r.ReadStartArray();
        return (r.ReadInt64(), r.ReadInt64());
    });

    /// <summary>A reason, for <c>fenced</c> and <c>not-active</c>.</summary>
    public static byte[] Text(string text)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteTextString(text);
        return w.Encode();
    }

    /// <exception cref="RecordingFormatException">It isn't one.</exception>
    public static string ReadText(ReadOnlyMemory<byte> body) => Read(body, r => r.ReadTextString());

    /// <summary>A frame of state, with the leader's clock as it sent it, in Unix milliseconds.</summary>
    public static byte[] Frame(long sentMs, ReadOnlyMemory<byte> payload)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteStartArray(2);
        w.WriteInt64(sentMs);
        w.WriteByteString(payload.Span);
        w.WriteEndArray();
        return w.Encode();
    }

    /// <exception cref="RecordingFormatException">It isn't one.</exception>
    public static (long SentMs, byte[] Payload) ReadFrame(ReadOnlyMemory<byte> body) => Read(body, r =>
    {
        r.ReadStartArray();
        return (r.ReadInt64(), r.ReadByteString());
    });

    /// <summary>A part of a snapshot: the first carries its header; the last says so.</summary>
    public static byte[] SnapshotPartOf(int index, bool last, byte[]? header, IReadOnlyList<byte[]> containers)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteStartArray(4);
        w.WriteInt32(index);
        w.WriteBoolean(last);
        if (header is null)
            w.WriteNull();
        else
            w.WriteByteString(header);
        w.WriteStartArray(containers.Count);
        foreach (var container in containers)
            w.WriteByteString(container);
        w.WriteEndArray();
        w.WriteEndArray();
        return w.Encode();
    }

    /// <exception cref="RecordingFormatException">It isn't one.</exception>
    public static (int Index, bool Last, byte[]? Header, List<byte[]> Containers) ReadSnapshotPart(ReadOnlyMemory<byte> body) => Read(body, r =>
    {
        r.ReadStartArray();
        var index = r.ReadInt32();
        var last = r.ReadBoolean();
        byte[]? header = null;
        if (r.PeekState() == CborReaderState.Null)
            r.ReadNull();
        else
            header = r.ReadByteString();
        var count = r.ReadStartArray() ?? throw new RecordingFormatException("A snapshot's part has no count.");
        var containers = new List<byte[]>(Math.Min(count, 4096));
        for (var i = 0; i < count; i++)
            containers.Add(r.ReadByteString());
        return (index, last, header, containers);
    });

    /// <summary>Splits a snapshot's containers into parts of about <see cref="SnapshotPart"/> bytes.</summary>
    public static IEnumerable<List<byte[]>> Parts(IReadOnlyList<byte[]> containers)
    {
        var part = new List<byte[]>();
        long bytes = 0;
        foreach (var container in containers)
        {
            if (part.Count > 0 && bytes + container.Length > SnapshotPart)
            {
                yield return part;
                part = [];
                bytes = 0;
            }
            part.Add(container);
            bytes += container.Length;
        }
        yield return part;
    }

    private static T Read<T>(ReadOnlyMemory<byte> body, Func<CborReader, T> read)
    {
        try
        {
            return read(new CborReader(body, CborConformanceMode.Lax));
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"A standby frame can't be read: {exception.Message}", exception);
        }
    }
}

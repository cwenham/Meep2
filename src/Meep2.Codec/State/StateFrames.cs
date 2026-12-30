using System.Formats.Cbor;
using Meep2.SDK.Messages;

namespace Meep2.Codec.State;

/// <summary>A frame of a state log, read: its epoch, its sequence number, when it was written, and its changes.</summary>
/// <param name="Epoch">The epoch it was written in: under standby, the leader's term (standby.md).</param>
/// <param name="Sequence">Its number, one more than the frame before.</param>
/// <param name="WrittenTicks">When it was written, in UTC ticks, on the writer's clock.</param>
/// <param name="Changes">Its changes, one chunk for each container, as <see cref="StateChunks"/> writes them.</param>
public sealed record StateFrame(long Epoch, long Sequence, long WrittenTicks, IReadOnlyList<ReadOnlyMemory<byte>> Changes);

/// <summary>What a container's chunk says of itself, without reading what the container holds.</summary>
/// <param name="Id">Which container it is.</param>
/// <param name="Sensitivity">How sensitive what the container holds may be, unmarked or above (sensitivity.md, Q951).</param>
/// <param name="IsSetAside">Whether it was set aside from a module that's gone, rather than being a running one's (Q796).</param>
/// <param name="IsLocal">For one set aside: whether it must stay on this daemon.</param>
public readonly record struct StateChunkInfo(ContainerId Id, Sensitivity Sensitivity, bool IsSetAside, bool IsLocal);

/// <summary>
/// Frames as a state log holds them, <c>[epoch, sequence, time, [changes…]]</c> (state-store.md, "The files"), written
/// and read for the log and for a standby's followers, which write the same bytes the leader did (standby.md).
/// </summary>
public static class StateFrames
{
    /// <summary>A frame's payload.</summary>
    public static byte[] Encode(long epoch, long sequence, long writtenTicks, IReadOnlyList<ReadOnlyMemory<byte>> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var frame = new CborWriter(CborConformanceMode.Lax);
        frame.WriteStartArray(4);
        frame.WriteInt64(epoch);
        frame.WriteInt64(sequence);
        frame.WriteInt64(writtenTicks);
        frame.WriteStartArray(changes.Count);
        foreach (var chunk in changes)
            frame.WriteEncodedValue(chunk.Span);
        frame.WriteEndArray();
        frame.WriteEndArray();
        return frame.Encode();
    }

    /// <summary>Reads a frame's payload. Its changes are slices of it, not yet read.</summary>
    /// <exception cref="RecordingFormatException">It isn't a frame.</exception>
    public static StateFrame Decode(ReadOnlyMemory<byte> payload)
    {
        try
        {
            var frame = new CborReader(payload, CborConformanceMode.Lax);
            frame.ReadStartArray();
            var epoch = frame.ReadInt64();
            var sequence = frame.ReadInt64();
            var written = frame.ReadInt64();
            var count = frame.ReadStartArray() ?? throw new RecordingFormatException("A frame's changes have no count.");
            var changes = new List<ReadOnlyMemory<byte>>(Math.Min(count, 4096));
            for (var c = 0; c < count; c++)
            {
                var at = payload.Length - frame.BytesRemaining;
                frame.SkipValue();
                changes.Add(payload[at..(payload.Length - frame.BytesRemaining)]);
            }
            return new StateFrame(epoch, sequence, written, changes);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"A frame can't be read: {exception.Message}", exception);
        }
    }

    /// <summary>Which container a chunk changes, read from its first items.</summary>
    /// <exception cref="RecordingFormatException">It isn't a container's chunk.</exception>
    public static ContainerId IdOf(ReadOnlyMemory<byte> chunk)
    {
        try
        {
            var reader = new CborReader(chunk, CborConformanceMode.Lax);
            reader.ReadStartArray();
            return new ContainerId(reader.ReadInt32(), reader.ReadTextString(), SavedState.TextOrNull(reader), reader.ReadTextString());
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"A container in the state can't be read: {exception.Message}", exception);
        }
    }

    /// <summary>What a chunk says of itself: which container it's of, how sensitive that is, and whether it was set aside.</summary>
    /// <exception cref="RecordingFormatException">It isn't a container's chunk.</exception>
    public static StateChunkInfo InfoOf(ReadOnlyMemory<byte> chunk)
    {
        var id = IdOf(chunk);
        try
        {
            var reader = new CborReader(chunk, CborConformanceMode.Lax);
            var items = reader.ReadStartArray() ?? 0;
            if (items <= 7)
                return new StateChunkInfo(id, Sensitivity.Unmarked, false, false);
            for (var i = 0; i < 7; i++)
                reader.SkipValue();
            var (aside, local, level) = ReadRest(reader, items);
            return new StateChunkInfo(id, level, aside is not null, local);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"A container in the state can't be read: {exception.Message}", exception);
        }
    }

    // What a chunk with this many items has after its entries: for one set aside, the place of the text it came from in the
    // header and whether it stays on this daemon; then its level, if it has one.
    internal static (int? Aside, bool Local, Sensitivity Level) ReadRest(CborReader reader, int items)
    {
        int? aside = items >= 9 ? reader.ReadInt32() : null;
        var local = aside is not null && reader.ReadBoolean();
        return (aside, local, items is 8 or >= 10 ? StateChunks.LevelOf(reader.ReadInt32()) : Sensitivity.Unmarked);
    }

    /// <summary>
    /// A frame's payload with only the changes <paramref name="keep"/> keeps, or the payload as it is if it keeps them
    /// all: for modules that say <c>@state=local</c>, whose changes never leave the daemon (standby.md, Q580), and those
    /// whose state is too sensitive to (sensitivity.md, Q854).
    /// </summary>
    public static ReadOnlyMemory<byte> Keeping(ReadOnlyMemory<byte> payload, Func<StateChunkInfo, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var frame = Decode(payload);
        var kept = frame.Changes.Where(chunk => keep(InfoOf(chunk))).ToList();
        return kept.Count == frame.Changes.Count ? payload : Encode(frame.Epoch, frame.Sequence, frame.WrittenTicks, kept);
    }

    /// <summary>
    /// CBOR with every time it holds (tagged as a time or a time with an offset) moved by <paramref name="ticks"/>, and
    /// everything else as it was: for a follower whose clock is apart from its leader's (standby.md, Q574). Messages held
    /// as values are segments of their own, kept whole: their times are what the message says, not when something's due.
    /// </summary>
    /// <exception cref="RecordingFormatException">It can't be read.</exception>
    public static byte[] ShiftTimes(ReadOnlyMemory<byte> cbor, long ticks)
    {
        try
        {
            var reader = new CborReader(cbor, CborConformanceMode.Lax, allowMultipleRootLevelValues: false);
            var writer = new CborWriter(CborConformanceMode.Lax);
            Copy(reader, writer, ticks, shifting: false, depth: 0);
            return writer.Encode();
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException)
        {
            throw new RecordingFormatException($"The state's times can't be moved: {exception.Message}", exception);
        }
    }

    /// <summary>A frame's payload with every time in its changes moved by <paramref name="ticks"/>; when it was written stays as it was.</summary>
    public static byte[] ShiftFrame(ReadOnlyMemory<byte> payload, long ticks)
    {
        var frame = Decode(payload);
        return Encode(frame.Epoch, frame.Sequence, frame.WrittenTicks, [.. frame.Changes.Select(chunk => (ReadOnlyMemory<byte>)ShiftTimes(chunk, ticks))]);
    }

    private const int MaxDepth = 64;

    private static void Copy(CborReader reader, CborWriter writer, long ticks, bool shifting, int depth)
    {
        if (depth > MaxDepth)
            throw new RecordingFormatException($"The state nests deeper than {MaxDepth}.");
        switch (reader.PeekState())
        {
            case CborReaderState.Tag:
            {
                var tag = reader.ReadTag();
                writer.WriteTag(tag);
                if ((ulong)tag == Tags.Entry)
                {
                    writer.WriteEncodedValue(reader.ReadEncodedValue().Span); // a message: kept whole
                    return;
                }
                Copy(reader, writer, ticks, (ulong)tag is Tags.Time or Tags.TimeOffset, depth + 1);
                return;
            }
            case CborReaderState.StartArray:
            {
                var count = reader.ReadStartArray();
                writer.WriteStartArray(count);
                var first = true;
                while (reader.PeekState() != CborReaderState.EndArray)
                {
                    // A time as [ticks, kind], or [UTC ticks, offset]: only its first item is a time.
                    Copy(reader, writer, ticks, shifting && first, depth + 1);
                    first = false;
                }
                reader.ReadEndArray();
                writer.WriteEndArray();
                return;
            }
            case CborReaderState.StartMap:
            {
                var count = reader.ReadStartMap();
                writer.WriteStartMap(count);
                while (reader.PeekState() != CborReaderState.EndMap)
                {
                    Copy(reader, writer, ticks, false, depth + 1);
                    Copy(reader, writer, ticks, false, depth + 1);
                }
                reader.ReadEndMap();
                writer.WriteEndMap();
                return;
            }
            case CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger when shifting:
            {
                var value = reader.ReadInt64();
                writer.WriteInt64(Math.Clamp(value + ticks, 0, DateTime.MaxValue.Ticks));
                return;
            }
            default:
                writer.WriteEncodedValue(reader.ReadEncodedValue().Span);
                return;
        }
    }
}

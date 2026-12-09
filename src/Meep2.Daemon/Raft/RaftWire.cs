using System.Formats.Cbor;
using Meep2.Codec;
using Meep2.Raft;

namespace Meep2.Daemon.Raft;

/// <summary>
/// Raft's messages, entries and saved state as CBOR, for the wire and the disk alike (raft.md, "Storage" and "Over
/// meep://"). Each is an array whose first item is its own version, so a later Meep can add items.
/// </summary>
internal static class RaftWire
{
    private const int Version = 1;

    /// <summary>The most messages one batch may carry.</summary>
    public const int MaxBatch = 4096;

    /// <summary>A batch of messages, as one Raft frame carries.</summary>
    public static byte[] WriteBatch(IReadOnlyCollection<RaftMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(messages.Count);
        foreach (var message in messages)
            Write(writer, message);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>The messages a Raft frame carries.</summary>
    /// <exception cref="RecordingFormatException">They can't be read.</exception>
    public static IReadOnlyList<RaftMessage> ReadBatch(ReadOnlyMemory<byte> cbor) => Reading(cbor, reader =>
    {
        var count = reader.ReadStartArray() ?? throw new RecordingFormatException("A batch of Raft messages has no length.");
        if (count > MaxBatch)
            throw new RecordingFormatException($"A batch of {count} Raft messages is more than the {MaxBatch} one may carry.");
        var messages = new List<RaftMessage>(count);
        for (var i = 0; i < count; i++)
            messages.Add(ReadMessage(reader));
        reader.ReadEndArray();
        return messages;
    });

    /// <summary>A batch of entries, as the log saves them.</summary>
    public static byte[] WriteEntries(IReadOnlyCollection<Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(entries.Count);
        foreach (var entry in entries)
            Write(writer, entry);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <exception cref="RecordingFormatException">They can't be read.</exception>
    public static IReadOnlyList<Entry> ReadEntries(ReadOnlyMemory<byte> cbor) => Reading(cbor, reader =>
    {
        var count = reader.ReadStartArray() ?? throw new RecordingFormatException("A batch of Raft entries has no length.");
        var entries = new List<Entry>(Math.Min(count, 65_536));
        for (var i = 0; i < count; i++)
            entries.Add(ReadEntry(reader));
        reader.ReadEndArray();
        return entries;
    });

    public static byte[] WriteHardState(HardState state)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(4);
        writer.WriteInt32(Version);
        writer.WriteInt64(state.Term);
        WriteText(writer, state.Vote);
        writer.WriteInt64(state.Commit);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <exception cref="RecordingFormatException">It can't be read.</exception>
    public static HardState ReadHardState(ReadOnlyMemory<byte> cbor) => Reading(cbor, reader =>
    {
        var count = Start(reader, 4, "hard state");
        var state = new HardState(reader.ReadInt64(), ReadText(reader), reader.ReadInt64());
        End(reader, count, 4);
        return state;
    });

    public static byte[] WriteMeta(SnapshotMeta meta)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        Write(writer, meta);
        return writer.Encode();
    }

    /// <exception cref="RecordingFormatException">It can't be read.</exception>
    public static SnapshotMeta ReadMeta(ReadOnlyMemory<byte> cbor) => Reading(cbor, ReadMeta);

    public static byte[] WriteConfiguration(Configuration configuration)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        Write(writer, configuration);
        return writer.Encode();
    }

    /// <exception cref="RecordingFormatException">It can't be read.</exception>
    public static Configuration ReadConfiguration(ReadOnlyMemory<byte> cbor) => Reading(cbor, ReadConfiguration);

    // ───── Writing ─────

    private static void Write(CborWriter writer, RaftMessage message)
    {
        writer.WriteStartArray(15);
        writer.WriteInt32(Version);
        writer.WriteInt32((int)message.Kind);
        writer.WriteTextString(message.From);
        writer.WriteTextString(message.To);
        writer.WriteInt64(message.Term);
        writer.WriteInt64(message.Index);
        writer.WriteInt64(message.LogTerm);
        writer.WriteInt64(message.Commit);
        writer.WriteStartArray(message.Entries.Count);
        foreach (var entry in message.Entries)
            Write(writer, entry);
        writer.WriteEndArray();
        writer.WriteBoolean(message.Reject);
        writer.WriteInt64(message.Hint);
        writer.WriteInt64(message.HintTerm);
        writer.WriteBoolean(message.Transfer);
        writer.WriteInt64(message.Context);
        if (message.Chunk is { } chunk)
        {
            writer.WriteStartArray(4);
            Write(writer, chunk.Meta);
            writer.WriteInt64(chunk.Offset);
            writer.WriteInt64(chunk.Total);
            writer.WriteByteString(chunk.Data.Span);
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteNull();
        }
        writer.WriteEndArray();
    }

    private static void Write(CborWriter writer, Entry entry)
    {
        writer.WriteStartArray(8);
        writer.WriteInt32(Version);
        writer.WriteInt64(entry.Term);
        writer.WriteInt64(entry.Index);
        writer.WriteInt32((int)entry.Kind);
        writer.WriteTextString(entry.Topic);
        writer.WriteByteString(entry.Data.Span);
        if (entry.Client is { } client)
        {
            writer.WriteStartArray(3);
            writer.WriteByteString(client.Client.ToByteArray());
            writer.WriteInt64(client.Serial);
            writer.WriteInt64(client.Acked);
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteNull();
        }
        if (entry.Configuration is { } configuration)
            Write(writer, configuration);
        else
            writer.WriteNull();
        writer.WriteEndArray();
    }

    private static void Write(CborWriter writer, SnapshotMeta meta)
    {
        writer.WriteStartArray(4);
        writer.WriteInt32(Version);
        writer.WriteInt64(meta.Index);
        writer.WriteInt64(meta.Term);
        Write(writer, meta.Configuration);
        writer.WriteEndArray();
    }

    private static void Write(CborWriter writer, Configuration configuration)
    {
        writer.WriteStartArray(5);
        writer.WriteInt32(Version);
        writer.WriteStartArray(configuration.Members.Count);
        foreach (var member in configuration.Members)
        {
            writer.WriteStartArray(5);
            writer.WriteTextString(member.Id);
            writer.WriteInt32((int)member.Role);
            writer.WriteTextString(member.Address);
            writer.WriteTextString(member.Key);
            if (member.Becomes is { } becomes)
                writer.WriteInt32((int)becomes);
            else
                writer.WriteNull();
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteInt32(configuration.Timing.HeartbeatMs);
        writer.WriteInt32(configuration.Timing.ElectionMs);
        writer.WriteBoolean(configuration.Timing.Lease);
        writer.WriteEndArray();
    }

    private static void WriteText(CborWriter writer, string? text)
    {
        if (text is null)
            writer.WriteNull();
        else
            writer.WriteTextString(text);
    }

    // ───── Reading ─────

    private static T Reading<T>(ReadOnlyMemory<byte> cbor, Func<CborReader, T> read)
    {
        var reader = new CborReader(cbor, CborConformanceMode.Lax);
        try
        {
            var value = read(reader);
            if (reader.BytesRemaining != 0)
                throw new RecordingFormatException("Raft's CBOR has bytes left over after what it holds.");
            return value;
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or ArgumentException)
        {
            throw new RecordingFormatException($"Raft's CBOR can't be read: {exception.Message}", exception);
        }
    }

    // Starts an array of at least `least` items and reads its version, which must be one this Meep knows.
    private static int Start(CborReader reader, int least, string what)
    {
        var count = reader.ReadStartArray() ?? throw new RecordingFormatException($"A Raft {what} has no length.");
        if (count < least)
            throw new RecordingFormatException($"A Raft {what} has {count} items, fewer than the {least} it must.");
        var version = reader.ReadInt32();
        if (version != Version)
            throw new RecordingFormatException($"A Raft {what} is of version {version}, which this Meep doesn't know.");
        return count;
    }

    // Skips the items a later version added, then ends the array.
    private static void End(CborReader reader, int count, int known)
    {
        for (var i = known; i < count; i++)
            reader.SkipValue();
        reader.ReadEndArray();
    }

    private static RaftMessage ReadMessage(CborReader reader)
    {
        var count = Start(reader, 15, "message");
        var kind = reader.ReadInt32();
        if (!Enum.IsDefined((MessageKind)kind))
            throw new RecordingFormatException($"A Raft message of kind {kind} isn't one this Meep knows.");
        var message = new RaftMessage((MessageKind)kind, reader.ReadTextString(), reader.ReadTextString(), reader.ReadInt64())
        {
            Index = reader.ReadInt64(),
            LogTerm = reader.ReadInt64(),
            Commit = reader.ReadInt64(),
        };
        var entryCount = reader.ReadStartArray() ?? throw new RecordingFormatException("A Raft message's entries have no length.");
        var entries = new List<Entry>(Math.Min(entryCount, 65_536));
        for (var i = 0; i < entryCount; i++)
            entries.Add(ReadEntry(reader));
        reader.ReadEndArray();
        message = message with
        {
            Entries = entries,
            Reject = reader.ReadBoolean(),
            Hint = reader.ReadInt64(),
            HintTerm = reader.ReadInt64(),
            Transfer = reader.ReadBoolean(),
            Context = reader.ReadInt64(),
        };
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
        }
        else
        {
            if (reader.ReadStartArray() != 4)
                throw new RecordingFormatException("A Raft snapshot piece must have 4 items.");
            var chunk = new SnapshotChunk(ReadMeta(reader), reader.ReadInt64(), reader.ReadInt64(), reader.ReadByteString());
            reader.ReadEndArray();
            if (chunk.Offset < 0 || chunk.Total < 0 || chunk.Offset + chunk.Data.Length > chunk.Total)
                throw new RecordingFormatException("A Raft snapshot piece reaches past the snapshot's end.");
            message = message with { Chunk = chunk };
        }
        End(reader, count, 15);
        return message;
    }

    private static Entry ReadEntry(CborReader reader)
    {
        var count = Start(reader, 8, "entry");
        var term = reader.ReadInt64();
        var index = reader.ReadInt64();
        var kind = reader.ReadInt32();
        if (!Enum.IsDefined((EntryKind)kind))
            throw new RecordingFormatException($"A Raft entry of kind {kind} isn't one this Meep knows.");
        var entry = new Entry(term, index, (EntryKind)kind) { Topic = reader.ReadTextString(), Data = reader.ReadByteString() };
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
        }
        else
        {
            if (reader.ReadStartArray() != 3)
                throw new RecordingFormatException("A Raft entry's client stamp must have 3 items.");
            var id = reader.ReadByteString();
            if (id.Length != 16)
                throw new RecordingFormatException("A Raft entry's client ID must be 16 bytes.");
            entry = entry with { Client = new ClientStamp(new Guid(id), reader.ReadInt64(), reader.ReadInt64()) };
            reader.ReadEndArray();
        }
        if (reader.PeekState() == CborReaderState.Null)
            reader.ReadNull();
        else
            entry = entry with { Configuration = ReadConfiguration(reader) };
        End(reader, count, 8);
        return entry;
    }

    private static SnapshotMeta ReadMeta(CborReader reader)
    {
        var count = Start(reader, 4, "snapshot");
        var meta = new SnapshotMeta(reader.ReadInt64(), reader.ReadInt64(), ReadConfiguration(reader));
        End(reader, count, 4);
        return meta;
    }

    private static Configuration ReadConfiguration(CborReader reader)
    {
        var count = Start(reader, 5, "configuration");
        var memberCount = reader.ReadStartArray() ?? throw new RecordingFormatException("A Raft configuration's members have no length.");
        if (memberCount > 1024)
            throw new RecordingFormatException($"A Raft configuration of {memberCount} members is more than the 1024 one may have.");
        var members = new List<Member>(memberCount);
        for (var i = 0; i < memberCount; i++)
        {
            var items = reader.ReadStartArray();
            if (items is null or < 4)
                throw new RecordingFormatException("A Raft member must have 4 items.");
            var id = reader.ReadTextString();
            var role = reader.ReadInt32();
            if (!Enum.IsDefined((MemberRole)role))
                throw new RecordingFormatException($"A Raft member's role {role} isn't one this Meep knows.");
            var address = reader.ReadTextString();
            var key = reader.ReadTextString();
            MemberRole? becomes = null;
            if (items >= 5)
            {
                if (reader.PeekState() == CborReaderState.Null)
                    reader.ReadNull();
                else if (reader.ReadInt32() is var next && Enum.IsDefined((MemberRole)next))
                    becomes = (MemberRole)next;
                else
                    throw new RecordingFormatException($"A Raft member's next role {next} isn't one this Meep knows.");
            }
            members.Add(new Member(id, (MemberRole)role, address, key, becomes));
            End(reader, items.Value, Math.Min(items.Value, 5));
        }
        reader.ReadEndArray();
        var timing = new GroupTiming(reader.ReadInt32(), reader.ReadInt32(), reader.ReadBoolean());
        End(reader, count, 5);
        return new Configuration(members, timing);
    }

    private static string? ReadText(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadTextString();
        reader.ReadNull();
        return null;
    }
}

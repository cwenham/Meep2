using System.Formats.Cbor;
using Meep2.Raft;

namespace Meep2.Daemon.Raft;

/// <summary>
/// The <c>note</c> topic: short texts written with <c>meep raft note</c>, to test a group with and to see its log carry on
/// (raft.md, "Room for steps 5 and 6"). Keeps the last thousand.
/// </summary>
internal sealed class RaftNotesTopic : IRaftTopic
{
    /// <summary>The topic's name.</summary>
    public const string TopicName = "note";

    /// <summary>The longest note, in UTF-8 bytes.</summary>
    public const int MaxBytes = 4096;

    private const int Keep = 1000;

    private readonly Queue<RaftNote> _notes = new();

    public string Name => TopicName;

    /// <summary>The notes kept, oldest first.</summary>
    public IReadOnlyList<RaftNote> Notes => [.. _notes];

    /// <summary>A note's command, for <see cref="Entry.Command"/>.</summary>
    public static byte[] Command(string from, DateTime at, string text)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(3);
        writer.WriteTextString(from);
        writer.WriteInt64(new DateTimeOffset(at.ToUniversalTime()).ToUnixTimeMilliseconds());
        writer.WriteTextString(text);
        writer.WriteEndArray();
        return writer.Encode();
    }

    public ReadOnlyMemory<byte> Apply(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // A note that can't be read is skipped by every member alike.
        if (Read(entry.Data, entry.Index) is { } note)
        {
            _notes.Enqueue(note);
            while (_notes.Count > Keep)
                _notes.Dequeue();
        }
        return default;
    }

    public byte[] Save()
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(_notes.Count);
        foreach (var note in _notes)
        {
            writer.WriteStartArray(4);
            writer.WriteInt64(note.Index);
            writer.WriteTextString(note.From);
            writer.WriteInt64(new DateTimeOffset(note.At).ToUnixTimeMilliseconds());
            writer.WriteTextString(note.Text);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        return writer.Encode();
    }

    public void Restore(ReadOnlySpan<byte> bytes)
    {
        _notes.Clear();
        if (bytes.IsEmpty)
            return;
        var reader = new CborReader(bytes.ToArray(), CborConformanceMode.Lax);
        var count = reader.ReadStartArray() ?? 0;
        for (var i = 0; i < count; i++)
        {
            reader.ReadStartArray();
            _notes.Enqueue(new RaftNote(reader.ReadInt64(), reader.ReadTextString(), DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64()).UtcDateTime, reader.ReadTextString()));
            reader.ReadEndArray();
        }
        reader.ReadEndArray();
    }

    private static RaftNote? Read(ReadOnlyMemory<byte> data, long index)
    {
        try
        {
            var reader = new CborReader(data, CborConformanceMode.Lax);
            if (reader.ReadStartArray() != 3)
                return null;
            return new RaftNote(index, reader.ReadTextString(), DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64()).UtcDateTime, reader.ReadTextString());
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

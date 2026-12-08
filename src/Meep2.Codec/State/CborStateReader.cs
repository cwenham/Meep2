using System.Formats.Cbor;
using Meep2.SDK.Messages;
using Meep2.SDK.State;

namespace Meep2.Codec.State;

/// <summary>Reads a container's entries back from CBOR, as <see cref="CborStateWriter"/> wrote them.</summary>
/// <param name="reader">Where the entry starts.</param>
/// <param name="messages">How the messages entries hold are made, when they're needed.</param>
internal sealed class CborStateReader(CborReader reader, SavedMessages messages) : StateReader
{
    // How many entries' fields are being read, one inside another.
    private int _fields;
    private int _entryStart;

    public override bool HasMore => _fields == 0 || reader.PeekState() != CborReaderState.EndArray;

    public override bool IsNull => HasMore && reader.PeekState() == CborReaderState.Null;

    public override string? ReadString()
    {
        if (!HasMore || TakeNull())
            return null;
        return reader.ReadTextString();
    }

    public override long ReadInt64() => HasMore ? reader.ReadInt64() : 0;

    public override double ReadDouble()
    {
        if (!HasMore)
            return 0;
        return reader.PeekState() is CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger ? reader.ReadInt64() : reader.ReadDouble();
    }

    public override bool ReadBoolean() => HasMore && reader.ReadBoolean();

    public override byte[]? ReadBytes()
    {
        if (!HasMore || TakeNull())
            return null;
        return reader.ReadByteString();
    }

    public override DateTime? ReadUtc()
    {
        if (!HasMore || TakeNull())
            return null;
        Expect(Tags.Time, "a time");
        var ticks = reader.ReadInt64();
        if (ticks is < 0 or > 3155378975999999999)
            throw new RecordingFormatException("A time in the state is out of range.");
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    public override TimeSpan? ReadDuration()
    {
        if (!HasMore || TakeNull())
            return null;
        Expect(Tags.Duration, "a duration");
        return TimeSpan.FromTicks(reader.ReadInt64());
    }

    public override Guid ReadGuid()
    {
        if (!HasMore)
            return Guid.Empty;
        Expect(Tags.Uuid, "a GUID");
        var bytes = reader.ReadByteString();
        return bytes.Length == 16 ? new Guid(bytes, bigEndian: true) : throw new RecordingFormatException("A GUID in the state isn't 16 bytes.");
    }

    public override Message? ReadMessage() => ReadSaved() is { } saved ? messages.Make(saved) : null;

    public override StateMessage? ReadStateMessage() => ReadSaved() is { } saved ? new StateMessage(saved, messages.Make) : null;

    // A message's segment as it was written, or null.
    private byte[]? ReadSaved()
    {
        if (!HasMore || TakeNull())
            return null;
        Expect(Tags.Entry, "a message");
        return reader.ReadByteString();
    }

    public override void Skip()
    {
        if (HasMore)
            reader.SkipValue();
    }

    internal override void StartFields()
    {
        reader.ReadStartArray();
        _fields++;
    }

    internal override void EndFields()
    {
        while (reader.PeekState() != CborReaderState.EndArray)
            reader.SkipValue(); // fields a later version wrote
        reader.ReadEndArray();
        _fields--;
    }

    internal override int StartList()
    {
        var count = reader.ReadStartArray();
        return count is { } length and >= 0 and <= 1_000_000
            ? length
            : throw new RecordingFormatException("A list in the state has no length, or too long a one.");
    }

    internal override void EndList() => reader.ReadEndArray();

    internal override void BeginEntry()
    {
        _entryStart = reader.BytesRemaining;
        reader.ReadStartArray();
    }

    internal override int EndEntry()
    {
        while (reader.PeekState() != CborReaderState.EndArray)
            reader.SkipValue();
        reader.ReadEndArray();
        return _entryStart - reader.BytesRemaining;
    }

    private bool TakeNull()
    {
        if (reader.PeekState() != CborReaderState.Null)
            return false;
        reader.ReadNull();
        return true;
    }

    private void Expect(ulong tag, string what)
    {
        if (reader.PeekState() != CborReaderState.Tag || (ulong)reader.ReadTag() != tag)
            throw new RecordingFormatException($"The state has something else where {what} should be.");
    }
}

/// <summary>How a saved message is made again: from its own segment, with the options and limits the state was read with.</summary>
internal sealed class SavedMessages(BuildOptions build, CodecLimits limits)
{
    /// <summary>Makes the message a segment holds.</summary>
    /// <exception cref="RecordingFormatException">The segment doesn't hold exactly one message.</exception>
    public Message Make(byte[] segment)
    {
        var read = PeerMessages.Read(segment, limits, build).Messages;
        return read.Count == 1 ? read[0].Message : throw new RecordingFormatException($"A saved message's segment holds {read.Count} messages, not one.");
    }
}

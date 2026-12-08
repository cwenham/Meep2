using System.Formats.Cbor;
using Meep2.SDK.Messages;
using Meep2.SDK.State;

namespace Meep2.Codec.State;

/// <summary>
/// Writes a container's entries as CBOR (state-store.md), each message in a segment of the codec's own inside its entry,
/// so it can be read on its own, when it's needed.
/// </summary>
/// <param name="options">How messages are written: their families as Q415 says, secrets left out.</param>
internal sealed class CborStateWriter(WriteOptions options) : StateWriter
{
    private int _entryStart;
    private SegmentWriter? _segment;

    /// <summary>What's written so far.</summary>
    public CborWriter Cbor { get; } = new(CborConformanceMode.Lax);

    public override void WriteNull() => Cbor.WriteNull();

    public override void WriteString(string? value)
    {
        if (value is null)
            Cbor.WriteNull();
        else
            Cbor.WriteTextString(value);
    }

    public override void WriteInt64(long value) => Cbor.WriteInt64(value);

    public override void WriteDouble(double value) => Cbor.WriteDouble(value);

    public override void WriteBoolean(bool value) => Cbor.WriteBoolean(value);

    public override void WriteBytes(ReadOnlySpan<byte> value) => Cbor.WriteByteString(value);

    public override void WriteUtc(DateTime? value)
    {
        if (value is not { } time)
        {
            Cbor.WriteNull();
            return;
        }
        Cbor.WriteTag((CborTag)Tags.Time);
        Cbor.WriteInt64((time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()).Ticks);
    }

    public override void WriteDuration(TimeSpan? value)
    {
        if (value is not { } duration)
        {
            Cbor.WriteNull();
            return;
        }
        Cbor.WriteTag((CborTag)Tags.Duration);
        Cbor.WriteInt64(duration.Ticks);
    }

    public override void WriteGuid(Guid value) => ValueWriter.WriteGuid(Cbor, value);

    public override void WriteMessage(Message? message)
    {
        if (message is null)
        {
            Cbor.WriteNull();
            return;
        }
        // One segment writer, emptied for each message, so a map of many messages doesn't make one each.
        if (_segment is null)
            _segment = new SegmentWriter(options, 1024);
        else
            _segment.Reset();
        _segment.Add(message);
        Cbor.WriteTag((CborTag)Tags.Entry);
        Cbor.WriteByteString(_segment.Finish());
    }

    public override void WriteStateMessage(StateMessage? message)
    {
        if (message?.Saved is { } saved)
        {
            Cbor.WriteTag((CborTag)Tags.Entry);
            Cbor.WriteByteString(saved);
        }
        else
        {
            WriteMessage(message?.Value);
        }
    }

    internal override void StartFields() => Cbor.WriteStartArray(null);

    internal override void EndFields() => Cbor.WriteEndArray();

    internal override void StartList(int count) => Cbor.WriteStartArray(count);

    internal override void EndList() => Cbor.WriteEndArray();

    internal override void BeginEntry()
    {
        Cbor.WriteStartArray(3);
        _entryStart = Cbor.BytesWritten;
    }

    internal override int EndEntry()
    {
        Cbor.WriteEndArray();
        return Cbor.BytesWritten - _entryStart + 1;
    }
}

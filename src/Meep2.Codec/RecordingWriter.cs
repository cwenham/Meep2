using System.Formats.Cbor;
using System.Security.Cryptography;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Codec;

/// <summary>
/// Writes a recording to a stream: its header, then its messages in segments of up to
/// <see cref="WriteOptions.SegmentBytes"/>, each compressed as a Zstandard frame and, if a signer is given, signed. Safe
/// to use from more than one thread: a message is added whole before another is.
/// </summary>
/// <remarks>
/// A segment is written when it's full, when <see cref="Flush"/> is called (as <c>Record</c> does each minute), and when
/// the writer is disposed, which also writes the closing block that says the recording ended cleanly.
/// </remarks>
public sealed class RecordingWriter : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly WriteOptions _options;
    private readonly IRecordingSigner? _signer;
    private readonly byte[] _headerHash;
    private readonly Lock _lock = new();
    private readonly List<string> _problems = [];
    private SegmentWriter? _segment;
    private bool _disposed;

    /// <summary>Starts a recording on <paramref name="stream"/>, writing its header.</summary>
    /// <param name="stream">
    /// Where it's written: from its start, or, positioned at the end of a recording, as another run of it.
    /// </param>
    /// <param name="header">What it says about itself. The options and signer fill in what they decide.</param>
    /// <param name="options">What's written of each message.</param>
    /// <param name="signer">What signs each segment, or null to leave it unsigned.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="stream"/> open when the writer is disposed.</param>
    public RecordingWriter(Stream stream, RecordingHeader header, WriteOptions? options = null, IRecordingSigner? signer = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(header);
        _stream = stream;
        _leaveOpen = leaveOpen;
        _options = options ?? WriteOptions.Default;
        _signer = signer;
        Header = header with
        {
            Bodies = _options.Bodies,
            Family = _options.Family,
            Redacted = [.. _options.Redact.Order(StringComparer.OrdinalIgnoreCase)],
            FamNames = [.. _options.FamNames.Order(StringComparer.Ordinal)],
            SigningKey = signer?.PublicKey,
        };
        var payload = Header.Encode();
        _headerHash = SHA256.HashData(payload);
        if (_stream.Position == 0)
        {
            _stream.Write(RecordingFile.Magic);
            Length = RecordingFile.Magic.Length;
        }
        Write(RecordingFile.HeaderBlock, payload);
        _stream.Flush();
    }

    /// <summary>
    /// Starts a recording in the file at <paramref name="path"/>, readable by its owner only, or a new run at the end of
    /// the one already there.
    /// </summary>
    /// <exception cref="IOException">The file isn't a recording, or can't be opened.</exception>
    public static RecordingWriter Open(string path, RecordingHeader header, WriteOptions? options = null, IRecordingSigner? signer = null)
    {
        var stream = RecordingFile.OpenToWrite(path);
        try
        {
            return new RecordingWriter(stream, header, options, signer);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>When the segment being filled got its first message, on the options' clock, or null if it has none yet.</summary>
    public DateTimeOffset? SegmentStarted { get; private set; }

    /// <summary>The header as written.</summary>
    public RecordingHeader Header { get; }

    /// <summary>How many messages have been recorded.</summary>
    public long Messages { get; private set; }

    /// <summary>How many messages couldn't be written, and were written as stubs with the reason (Q439).</summary>
    public long Unwritable { get; private set; }

    /// <summary>How many segments have been written.</summary>
    public long Segments { get; private set; }

    /// <summary>How many bytes have been written.</summary>
    public long Length { get; private set; }

    /// <summary>Why the first few messages that couldn't be written couldn't be.</summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            lock (_lock)
                return [.. _problems];
        }
    }

    /// <summary>Records <paramref name="message"/> and as much of its family as the options say.</summary>
    public void Add(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_segment is null)
            {
                _segment = new SegmentWriter(_options);
                SegmentStarted = _options.Clock.GetUtcNow();
            }
            _segment.Add(message);
            Messages++;
            if (_segment.IsFull)
                CloseSegment();
        }
    }

    /// <summary>Writes the open segment, if it holds anything, and flushes the stream.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            CloseSegment();
            _stream.Flush();
        }
    }

    /// <summary>Writes the open segment and the closing block, and closes the stream unless told to leave it open.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                CloseSegment();
                WriteEnd();
                _stream.Flush();
            }
            finally
            {
                if (!_leaveOpen)
                    _stream.Dispose();
            }
        }
    }

    private void CloseSegment()
    {
        if (_segment is not { RecordedCount: > 0 } segment)
            return;
        _segment = null;
        SegmentStarted = null;
        var raw = segment.Finish();
        var frame = RecordingFile.Compress(raw);

        var info = new CborWriter(CborConformanceMode.Lax);
        info.WriteStartMap(6);
        info.WriteInt32(RecordingFile.InfoSequence);
        info.WriteInt64(Segments);
        info.WriteInt32(RecordingFile.InfoFirst);
        RecordingFile.WriteTicks(info, segment.First);
        info.WriteInt32(RecordingFile.InfoLast);
        RecordingFile.WriteTicks(info, segment.Last);
        info.WriteInt32(RecordingFile.InfoCount);
        info.WriteInt32(segment.RecordedCount);
        info.WriteInt32(RecordingFile.InfoRawLength);
        info.WriteInt32(raw.Length);
        info.WriteInt32(RecordingFile.InfoEmitters);
        info.WriteStartArray(segment.Emitters.Count);
        foreach (var emitter in segment.Emitters.OrderBy(e => e.Number))
        {
            info.WriteStartArray(4);
            info.WriteInt32(emitter.Number);
            info.WriteTextString(emitter.Verb);
            WriteTextOrNull(info, emitter.Name);
            WriteTextOrNull(info, emitter.Inflection);
            info.WriteEndArray();
        }
        info.WriteEndArray();
        info.WriteEndMap();
        var infoBytes = info.Encode();

        var block = new CborWriter(CborConformanceMode.Lax);
        block.WriteStartArray(3);
        block.WriteByteString(infoBytes);
        block.WriteByteString(frame);
        WriteSignature(block, RecordingFile.Signed(_headerHash, RecordingFile.SegmentBlock, infoBytes, frame));
        block.WriteEndArray();
        Write(RecordingFile.SegmentBlock, block.Encode());

        Segments++;
        Unwritable += segment.UnwritableCount;
        foreach (var problem in segment.Problems)
        {
            if (_problems.Count < 10)
                _problems.Add(problem);
        }
    }

    private void WriteEnd()
    {
        var end = new CborWriter(CborConformanceMode.Lax);
        end.WriteStartMap(4);
        end.WriteInt32(RecordingFile.EndSegments);
        end.WriteInt64(Segments);
        end.WriteInt32(RecordingFile.EndMessages);
        end.WriteInt64(Messages);
        end.WriteInt32(RecordingFile.EndUnwritable);
        end.WriteInt64(Unwritable);
        end.WriteInt32(RecordingFile.EndClosed);
        RecordingFile.WriteTicks(end, _options.Clock.GetUtcNow().UtcDateTime);
        end.WriteEndMap();
        var endBytes = end.Encode();

        var block = new CborWriter(CborConformanceMode.Lax);
        block.WriteStartArray(2);
        block.WriteByteString(endBytes);
        WriteSignature(block, RecordingFile.Signed(_headerHash, RecordingFile.EndBlock, endBytes, []));
        block.WriteEndArray();
        Write(RecordingFile.EndBlock, block.Encode());
    }

    private void WriteSignature(CborWriter block, byte[] signed)
    {
        if (_signer is null)
            block.WriteNull();
        else
            block.WriteByteString(_signer.Sign(signed));
    }

    private void Write(byte kind, byte[] payload)
    {
        RecordingFile.WriteBlock(_stream, kind, payload);
        Length += RecordingFile.BlockHead + payload.Length;
    }

    private static void WriteTextOrNull(CborWriter writer, string? text)
    {
        if (text is null)
            writer.WriteNull();
        else
            writer.WriteTextString(text);
    }
}

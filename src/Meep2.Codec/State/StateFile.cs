using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;

namespace Meep2.Codec.State;

/// <summary>
/// The layout of a state file (state-store.md, "The files"): eight bytes of magic, then blocks, each
/// <c>[kind: 1 byte][length: 4 bytes][CRC-32 of the payload: 4 bytes][payload]</c>, big-endian. A payload starts with a
/// byte saying whether the rest is compressed. It knows nothing of modules, so Raft's log can use it too.
/// </summary>
public static class StateFile
{
    /// <summary>The magic a state file starts with: 0x89, then "MEEPSTA", so it's never taken for text.</summary>
    public static ReadOnlySpan<byte> Magic => [0x89, (byte)'M', (byte)'E', (byte)'E', (byte)'P', (byte)'S', (byte)'T', (byte)'A'];

    /// <summary>The bytes before a block's payload.</summary>
    public const int BlockHead = 9;

    /// <summary>A payload smaller than this isn't compressed (Q413).</summary>
    public const int CompressFrom = 128;

    private const byte Raw = 0;
    private const byte Zstandard = 1;

    /// <summary>A block, ready to write: its head, then its payload, compressed if that's worth it.</summary>
    public static byte[] Block(byte kind, ReadOnlySpan<byte> payload)
    {
        byte[] body;
        if (payload.Length >= CompressFrom)
        {
            var frame = RecordingFile.Compress(payload);
            body = new byte[1 + frame.Length];
            body[0] = Zstandard;
            frame.CopyTo(body, 1);
        }
        else
        {
            body = new byte[1 + payload.Length];
            body[0] = Raw;
            payload.CopyTo(body.AsSpan(1));
        }
        var block = new byte[BlockHead + body.Length];
        block[0] = kind;
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(1), (uint)body.Length);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(5), Crc32.HashToUInt32(body));
        body.CopyTo(block, BlockHead);
        return block;
    }

    /// <summary>
    /// Reads a state file's blocks, as far as they're whole. A block cut short at the end, as a write interrupted by a
    /// crash leaves, ends the reading quietly, and <see cref="Blocks.Whole"/> says where to cut the file back to. A block
    /// that's wrong with more after it is damage, which <see cref="Blocks.Damage"/> describes; reading stops there too,
    /// since what follows can't be trusted to follow it.
    /// </summary>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static Blocks Read(string path, CodecLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var bytes = File.ReadAllBytes(path);
        var read = new List<Block>();
        if (bytes.Length < Magic.Length)
        {
            // A file whose making was cut short is as good as none.
            return new Blocks(read, 0, Magic[..bytes.Length].SequenceEqual(bytes) ? null : "it's too short to be a state file");
        }
        // A log has room made ahead of its blocks with zeros (StateLog): the file is taken to end after its last byte
        // that isn't zero. A block whose own last bytes are zeros can reach past that, and its checksum says it's whole.
        long last = bytes.AsSpan().LastIndexOfAnyExcept((byte)0) + 1;
        if (last < Magic.Length && Magic[..(int)last].SequenceEqual(bytes.AsSpan(0, (int)last)))
            return new Blocks(read, 0, null); // its magic was cut short as it was made
        if (!bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            return new Blocks(read, 0, "it isn't a state file");
        long at = Magic.Length;
        while (true)
        {
            var left = bytes.Length - at;
            if (at >= last)
                return new Blocks(read, at, null);
            if (left < BlockHead)
                return new Blocks(read, at, null); // cut short
            var head = bytes.AsSpan((int)at, BlockHead);
            var length = BinaryPrimitives.ReadUInt32BigEndian(head[1..]);
            if (length > (uint)limits.MaxBlockBytes + 1 || length == 0)
            {
                // A head only partly written, with nothing after it, is a write that didn't finish.
                return at + BlockHead >= last
                    ? new Blocks(read, at, null)
                    : new Blocks(read, at, $"the block at byte {at} says it's {length:N0} bytes long");
            }
            var end = at + BlockHead + length;
            if (end > bytes.Length)
                return new Blocks(read, at, null); // cut short
            var body = bytes.AsMemory((int)(at + BlockHead), (int)length);
            if (Crc32.HashToUInt32(body.Span) != BinaryPrimitives.ReadUInt32BigEndian(head[5..]))
            {
                // At the very end, a write that didn't finish; with more after it, damage.
                return end >= last
                    ? new Blocks(read, at, null)
                    : new Blocks(read, at, $"the block at byte {at} doesn't match its checksum");
            }
            byte[] payload;
            try
            {
                payload = body.Span[0] switch
                {
                    Raw => body.Span[1..].ToArray(),
                    Zstandard => Decompress(body.Span[1..], limits),
                    var flag => throw new RecordingFormatException($"the block at byte {at} is stored in a way ({flag}) this Meep doesn't know"),
                };
            }
            catch (RecordingFormatException exception)
            {
                return new Blocks(read, at, exception.Message);
            }
            read.Add(new Block(head[0], payload, at));
            at = end;
        }
    }

    // A compressed payload, which says its own length in its frame's header.
    private static byte[] Decompress(ReadOnlySpan<byte> frame, CodecLimits limits)
    {
        if (!System.IO.Compression.ZstandardDecoder.TryGetMaxDecompressedLength(frame, out var length) || length > limits.MaxBlockBytes)
            throw new RecordingFormatException("a block's frame doesn't say how long it is, or says it's too long");
        return RecordingFile.Decompress(frame, (int)length, limits with { MaxSegmentBytes = limits.MaxBlockBytes });
    }

    /// <summary>
    /// Writes a whole file of blocks through a temporary file, syncs it, renames it into place and syncs the folder, so
    /// the file is either there whole or not there (state-store.md, "Keeping them whole").
    /// </summary>
    public static void WriteWhole(string path, IEnumerable<byte[]> blocks, bool sync)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, BufferSize = 64 * 1024 };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = Meep2.Shared.PrivateFolders.File;
        using (var stream = new FileStream(temporary, options))
        {
            stream.Write(Magic);
            foreach (var block in blocks)
                stream.Write(block);
            stream.Flush(flushToDisk: sync);
        }
        File.Move(temporary, path, overwrite: true);
        if (sync)
            SyncFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    /// <summary>Syncs a folder, so a file made, renamed or deleted in it lasts a crash. Does nothing on Windows.</summary>
    public static void SyncFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
            return;
        var handle = Open(folder, 0);
        if (handle < 0)
            return;
        try
        {
            Fsync(handle);
        }
        finally
        {
            Close(handle);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int handle);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int handle);
}

/// <summary>A block of a state file: its kind, its payload (decompressed), and where it starts.</summary>
public sealed record Block(byte Kind, byte[] Payload, long Position);

/// <summary>What reading a state file found.</summary>
/// <param name="Read">The whole blocks, in order.</param>
/// <param name="Whole">How many bytes of the file are whole blocks: where to cut it back to.</param>
/// <param name="Damage">Why reading stopped before the end, other than a block cut short at the end; null if it didn't.</param>
public sealed record Blocks(IReadOnlyList<Block> Read, long Whole, string? Damage);

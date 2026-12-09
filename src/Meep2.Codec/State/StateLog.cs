using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meep2.Codec.State;

/// <summary>
/// A file blocks are added to, one after another (state-store.md, "Wear"). Room is made ahead of them in steps of
/// zeros, so writing a block changes neither the file's length nor where its data lies; on Linux it's then synced with
/// <c>fdatasync</c>, which writes the block's page and nothing of the file's metadata. On a Pi's SD card that's a
/// quarter of what an append and <c>fsync</c> write. <see cref="StateFile.Read"/> takes zeros after the last block as
/// the end.
/// </summary>
public sealed class StateLog : IDisposable
{
    /// <summary>How much room is made at a time.</summary>
    public const int Step = 64 * 1024;

    private readonly FileStream _file;
    private readonly bool _sync;

    // The file's length, zeros included, kept here as blocks are written through the handle and not the stream.
    private long _length;

    private StateLog(FileStream file, long end, bool sync)
    {
        _file = file;
        End = end;
        _sync = sync;
    }

    /// <summary>Where the last whole block ends, and the next starts.</summary>
    public long End { get; private set; }

    /// <summary>
    /// Opens a file to add blocks to, readable by its owner only, making it with its magic if it isn't there, and
    /// cutting it back to <paramref name="whole"/> bytes if it is. Less than the magic starts it afresh.
    /// </summary>
    /// <exception cref="IOException">It can't be opened.</exception>
    public static StateLog Open(string path, long whole, bool sync)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = Meep2.Shared.PrivateFolders.File;
        var file = new FileStream(path, options);
        try
        {
            var log = new StateLog(file, whole < StateFile.Magic.Length ? 0 : whole, sync);
            if (whole < StateFile.Magic.Length)
            {
                log.SetLength(0);
                log.Write(StateFile.Magic);
            }
            else
            {
                log.SetLength(whole);
            }
            return log;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Adds blocks after the last, and syncs them if the log was opened to.</summary>
    /// <exception cref="IOException">They couldn't all be written. The log is cut back to where it was.</exception>
    public void Add(IReadOnlyList<byte[]> blocks) => Add(blocks, sync: true);

    /// <summary>
    /// Adds blocks after the last, and syncs them if <paramref name="sync"/> says to and the log was opened to. Blocks
    /// not synced are synced by the next add that is; a crash before then may lose them, which the checksums notice.
    /// </summary>
    /// <exception cref="IOException">They couldn't all be written. The log is cut back to where it was.</exception>
    public void Add(IReadOnlyList<byte[]> blocks, bool sync)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var start = End;
        try
        {
            foreach (var block in blocks)
                Write(block);
            if (sync)
                Sync();
        }
        catch (IOException)
        {
            Cut(start);
            throw;
        }
    }

    /// <summary>Adds one block after the last, and syncs it if the log was opened to.</summary>
    /// <exception cref="IOException">It couldn't be written. The log is cut back to where it was.</exception>
    public void Add(byte[] block) => Add([block]);

    private void Write(ReadOnlySpan<byte> bytes)
    {
        var end = End + bytes.Length;
        if (end > _length)
        {
            // Real zeros, not fallocate: on ext4 an extent fallocate makes is marked unwritten, and writing into it
            // changes the metadata the zeros are here to leave alone.
            var length = (end + Step - 1) / Step * Step;
            RandomAccess.Write(_file.SafeFileHandle, new byte[length - _length], _length);
            _length = length;
        }
        RandomAccess.Write(_file.SafeFileHandle, bytes, End);
        End = end;
    }

    private void Sync()
    {
        if (!_sync)
            return;
        if (OperatingSystem.IsLinux())
        {
            if (Fdatasync(_file.SafeFileHandle) != 0)
                throw new IOException($"fdatasync failed ({Marshal.GetLastPInvokeErrorMessage()})");
        }
        else
        {
            _file.Flush(flushToDisk: true);
        }
    }

    // Takes back a write that failed part way. Opening mends what this can't.
    private void Cut(long whole)
    {
        try
        {
            SetLength(whole);
        }
        catch (IOException)
        {
        }
        End = whole;
    }

    private void SetLength(long length)
    {
        RandomAccess.SetLength(_file.SafeFileHandle, length);
        _length = length;
    }

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    [DllImport("libc", EntryPoint = "fdatasync", SetLastError = true)]
    private static extern int Fdatasync(SafeFileHandle handle);
}

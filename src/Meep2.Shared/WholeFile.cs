using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Meep2.Shared;

/// <summary>
/// Replaces a file whole: what's new is written to a temporary file beside it, which is then renamed over it. So
/// whoever reads the file finds all of what was there or all of what's new, even if Meep is killed part-way, the disk
/// fills up, or two writers are at it at once (whole-files.md).
/// </summary>
/// <remarks>
/// <para>
/// A symbolic link stays, and the file it leads to is replaced. The new file is given the old one's owner, group and
/// permissions, with its access-control list, and on macOS its extended attributes. A file that may not be written to
/// isn't replaced, though the folder would allow it.
/// </para>
/// <para>
/// What can't be replaced is written over where it is, as any program would: a device, a named pipe or one of this
/// process's open files, such as <c>/dev/stdout</c>; a file with other names (hard links), which would go on leading to
/// the old one; one whose owner or permissions the new file can't be given; and one that can't be renamed over, or whose
/// folder can't have a new file. Only those can be left cut short.
/// </para>
/// <para>
/// Unless it's told to wait for the disk, a power cut just after can lose what's new, as it can with any file, and on some
/// file systems leave it cut short (Q1014).
/// </para>
/// </remarks>
public static class WholeFile
{
    // A name that starts with a dot, so that listings, and Watch, leave it out, and says whose it is if it's left behind.
    private const string TemporaryStart = ".meep-";
    private const string TemporaryEnd = ".saving";

    // As the kernel limits a chain of links.
    private const int MostLinks = 40;

    // As File.WriteAllText writes: no byte order mark, and text that can't be UTF-8 is an error.
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Whether <paramref name="path"/> is named as the temporary files here are, which are there for a moment, or left
    /// behind by a program that was killed.
    /// </summary>
    public static bool IsTemporary(string path)
    {
        var name = Path.GetFileName(path.AsSpan());
        return name.StartsWith(TemporaryStart, StringComparison.Ordinal) && name.EndsWith(TemporaryEnd, StringComparison.Ordinal);
    }

    /// <summary>Makes the file at <paramref name="path"/> hold what <paramref name="write"/> writes, and nothing else.</summary>
    /// <param name="path">The file, which needn't be there. Its folder must be.</param>
    /// <param name="readers">Who may read it.</param>
    /// <param name="write">Writes what it's to hold. Called a second time if the file turns out to be one that can't be replaced.</param>
    /// <param name="waitForDisk">
    /// Whether to return only once the disk has it, so that a power cut can't lose it or leave it cut short. It takes
    /// milliseconds on an SSD or a good SD card, and far longer on a slow one.
    /// </param>
    /// <param name="cancellationToken">Gives up, leaving the file as it was.</param>
    /// <exception cref="IOException">It can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It may not be written.</exception>
    public static async Task WriteAsync(string path, WholeFileReaders readers, Func<Stream, CancellationToken, Task> write, bool waitForDisk = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();
        var old = FileStatus.Of(path);
        if (CanBeReplaced(path, old) && await ReplaceAsync(path, old, readers, write, waitForDisk, cancellationToken).ConfigureAwait(false))
            return;

        if (readers == WholeFileReaders.YouAlone && old is { IsRegular: true } && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, PrivateFolders.File);
        var stream = new FileStream(path, Options(FileMode.Create, usersAlone: readers != WholeFileReaders.AsUsual));
        await using (stream.ConfigureAwait(false))
        {
            await write(stream, cancellationToken).ConfigureAwait(false);
            if (waitForDisk)
                await stream.FlushToDiskAsync(cancellationToken).ConfigureAwait(false);
        }
        if (waitForDisk && old is null)
            SyncFolderOf(path);
    }

    /// <summary>
    /// Makes the file at <paramref name="path"/> hold <paramref name="text"/> and nothing else, in UTF-8 without a byte
    /// order mark, as <see cref="File.WriteAllTextAsync(string, string, CancellationToken)"/> does, but whole.
    /// </summary>
    /// <param name="path">The file, which needn't be there. Its folder must be.</param>
    /// <param name="readers">Who may read it.</param>
    /// <param name="text">What it's to hold.</param>
    /// <param name="waitForDisk">Whether to return only once the disk has it, as in <see cref="WriteAsync"/>.</param>
    /// <param name="cancellationToken">Gives up, leaving the file as it was.</param>
    /// <exception cref="IOException">It can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It may not be written.</exception>
    /// <exception cref="EncoderFallbackException">The text can't be written as UTF-8. The file is as it was.</exception>
    public static async Task WriteTextAsync(string path, WholeFileReaders readers, string text, bool waitForDisk = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = s_utf8.GetBytes(text);
        await WriteAsync(path, readers, (stream, cancel) => stream.WriteAsync(bytes, cancel).AsTask(), waitForDisk, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the disk has all that's been written to a file. What has no disk, such as a named pipe, doesn't wait.
    /// </summary>
    /// <exception cref="IOException">The disk couldn't take it.</exception>
    public static async Task FlushToDiskAsync(this FileStream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Waits until the disk has the name of the file at <paramref name="path"/>, which its folder keeps, so a file that's
    /// been made or renamed is still there after a power cut. Links are followed. Does nothing on Windows.
    /// </summary>
    /// <exception cref="IOException">The folder can't be read, or the disk couldn't take it.</exception>
    public static void SyncFolderOf(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows())
            return;
        var folder = Path.GetDirectoryName(Followed(path)) ?? "/";
        using var handle = new SafeFileHandle(Open(folder, 0), ownsHandle: true); // .NET won't open a folder
        if (handle.IsInvalid)
            throw new IOException($"Couldn't wait for the disk to have {folder}: {Marshal.GetLastPInvokeErrorMessage()}.");
        RandomAccess.FlushToDisk(handle);
    }

    private static bool CanBeReplaced(string path, FileStatus? old) =>
        old is null or { IsRegular: true, Names: <= 1 } && !IsOpenFile(path);

    // Replaces the file, or returns false, leaving everything as it was, if it can't be.
    private static async Task<bool> ReplaceAsync(string path, FileStatus? old, WholeFileReaders readers, Func<Stream, CancellationToken, Task> write, bool waitForDisk, CancellationToken cancellationToken)
    {
        var target = Followed(path);
        var keeps = readers == WholeFileReaders.YouAlone ? null : old;
        if (keeps is not null)
            DemandWritable(path);

        var temporary = Path.Join(Path.GetDirectoryName(target), $"{TemporaryStart}{Guid.NewGuid():N}{TemporaryEnd}");
        FileStream stream;
        try
        {
            stream = new FileStream(temporary, Options(FileMode.CreateNew, usersAlone: old is not null || readers != WholeFileReaders.AsUsual));
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or DirectoryNotFoundException or PathTooLongException)
        {
            return false; // and if the file itself can't be made, writing it says why, by its own name
        }

        var replaced = false;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                if (keeps is { } status && !TryMakeLike(target, status, stream, temporary))
                    return false;
                await write(stream, cancellationToken).ConfigureAwait(false);
                if (waitForDisk)
                    await stream.FlushToDiskAsync(cancellationToken).ConfigureAwait(false); // before the rename, so the name never leads to less
            }
            replaced = TryRename(temporary, target);
            if (replaced && waitForDisk)
                SyncFolderOf(target);
            return replaced;
        }
        finally
        {
            if (!replaced)
                Delete(temporary);
        }
    }

    // Not every file can be replaced though a new one can be made beside it: one a container has mounted there, say, or
    // another user's in a sticky folder, such as /tmp.
    private static bool TryRename(string temporary, string target)
    {
        try
        {
            File.Move(temporary, target, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Delete(string temporary)
    {
        if (!TryDelete(temporary) && OperatingSystem.IsMacOS() && ClearListOnMac(temporary))
            TryDelete(temporary);
    }

    private static bool TryDelete(string temporary)
    {
        try
        {
            File.Delete(temporary);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false; // what went wrong before this is what's worth saying, and its name says what it is
        }
    }

    // A rename asks only the folder, so a file that's read-only, or someone else's, is asked first, by opening it.
    private static void DemandWritable(string path)
    {
        using (File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
        }
    }

    // Where the links from a path lead, whether or not there's a file there yet.
    private static string Followed(string path) => OperatingSystem.IsWindows()
        ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path)
        : RealPaths.Of(Path.GetFullPath(path));

    // Whether a path is one of this process's open files, or a link to one, as /dev/stdout is. When the output is sent to
    // a file, the system says it's a regular one, but whoever else has it open would go on writing to the one replaced.
    private static bool IsOpenFile(string path)
    {
        if (OperatingSystem.IsWindows())
            return false;
        var at = Path.GetFullPath(path);
        for (var links = 0; links < MostLinks; links++)
        {
            if (at.StartsWith("/dev/fd/", StringComparison.Ordinal) || at.StartsWith("/proc/", StringComparison.Ordinal))
                return true;
            if (new FileInfo(at).LinkTarget is not { } target)
                return false;
            at = Path.GetFullPath(target, Path.GetDirectoryName(at)!);
        }
        return false;
    }

    private static FileStreamOptions Options(FileMode mode, bool usersAlone)
    {
        var options = usersAlone ? PrivateFolders.NewFile(mode) : new FileStreamOptions { Mode = mode, Access = FileAccess.Write };
        options.Options = FileOptions.Asynchronous;
        return options;
    }

    // ---- The old file's owner and permissions ----

    // Gives the new file the old one's owner, group, access-control list and permissions. False if it can't have them.
    private static bool TryMakeLike(string path, FileStatus old, FileStream stream, string temporary)
    {
        if (OperatingSystem.IsWindows())
            return true; // it has its folder's
        if (FileStatus.Of(stream.SafeFileHandle) is not { } made)
            return false;
        if ((made.User != old.User || made.Group != old.Group)
            && ChangeOwner(temporary, made.User == old.User ? uint.MaxValue : old.User, made.Group == old.Group ? uint.MaxValue : old.Group) != 0)
        {
            return false;
        }
        if (!(OperatingSystem.IsMacOS() ? CopyOnMac(path, temporary) : CopyListOnLinux(path, temporary)))
            return false;
        try
        {
            File.SetUnixFileMode(stream.SafeFileHandle, old.Permissions);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // copyfile's flags for the access-control list and the extended attributes, Finder's tags among them.
    private const uint CopyListAndAttributes = 1 | 4;

    private static bool CopyOnMac(string from, string to) => CopyFile(from, to, 0, CopyListAndAttributes) == 0;

    // A list can say that a file may not be deleted, which then can't be renamed either. The temporary file may have one
    // like that from the old file or from its folder.
    [SupportedOSPlatform("macos")]
    private static bool ClearListOnMac(string path)
    {
        var none = MakeList(0);
        if (none == 0)
            return false;
        try
        {
            File.SetUnixFileMode(path, PrivateFolders.File); // first, as the list may have kept others from reading it
            return SetList(path, ExtendedList, none) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            FreeList(none);
        }
    }

    // ACL_TYPE_EXTENDED, the only kind macOS has.
    private const int ExtendedList = 0x100;

    // Linux keeps a file's list in an extended attribute, and a new file may have been given one by its folder.
    private const string AccessList = "system.posix_acl_access";
    private const int NoAttribute = 61;
    private const int NotSupported = 95;

    private static bool CopyListOnLinux(string from, string to)
    {
        var length = GetAttribute(from, AccessList, null, 0);
        if (length < 0)
        {
            return Marshal.GetLastPInvokeError() is NoAttribute or NotSupported
                && (RemoveAttribute(to, AccessList) == 0 || Marshal.GetLastPInvokeError() is NoAttribute or NotSupported);
        }
        var list = new byte[length];
        return GetAttribute(from, AccessList, list, list.Length) == length && SetAttribute(to, AccessList, list, length, 0) == 0;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int ChangeOwner([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint user, uint group);

    [DllImport("libc", EntryPoint = "copyfile", SetLastError = true)]
    private static extern int CopyFile([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, nint state, uint flags);

    [DllImport("libc", EntryPoint = "acl_init", SetLastError = true)]
    private static extern nint MakeList(int entries);

    [DllImport("libc", EntryPoint = "acl_set_file", SetLastError = true)]
    private static extern int SetList([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type, nint list);

    [DllImport("libc", EntryPoint = "acl_free")]
    private static extern int FreeList(nint list);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[]? value, nint size);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nint size, int flags);

    [DllImport("libc", EntryPoint = "removexattr", SetLastError = true)]
    private static extern int RemoveAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}

/// <summary>Who may read a file <see cref="WholeFile"/> writes.</summary>
public enum WholeFileReaders
{
    /// <summary>Whoever could read the one it replaces; a new one, whoever the system usually lets.</summary>
    AsUsual,

    /// <summary>Whoever could read the one it replaces; a new one, you alone.</summary>
    YouAloneIfNew,

    /// <summary>You alone, whoever could read the one it replaces.</summary>
    YouAlone,
}

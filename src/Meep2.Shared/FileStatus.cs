using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meep2.Shared;

/// <summary>
/// What the system says of a file that .NET doesn't: whether it's a regular file, rather than a device, a named pipe or
/// a socket, who it belongs to, and how many names it has. Links are followed.
/// </summary>
/// <param name="IsRegular">Whether it's a regular file. .NET calls a device or a pipe a normal file of length 0.</param>
/// <param name="Permissions">What its owner, its group and everyone may do with it.</param>
/// <param name="User">The user it belongs to. 0 on Windows.</param>
/// <param name="Group">The group it belongs to. 0 on Windows.</param>
/// <param name="Names">How many names it has: more than one if there are hard links to it. 1 on Windows.</param>
public readonly record struct FileStatus(bool IsRegular, UnixFileMode Permissions, uint User, uint Group, int Names)
{
    // The file type bits of a mode, as .NET's native layer reports them on every Unix.
    private const int TypeMask = 0xF000;
    private const int Regular = 0x8000;
    private const int PermissionMask = 0x1FF;

    // .NET's own wrapper of stat and fstat (System.Native), which lays out its FileStatus the same on every Unix: Flags,
    // Mode, Uid and Gid, each 32 bits, then the size, times and numbers, and last the count of names, which .NET 11 added.
    // The buffer is larger than the whole structure, and zeros where a later .NET puts nothing.
    private const int StatusSize = 512;
    private const int ModeAt = 4;
    private const int UserAt = 8;
    private const int GroupAt = 12;
    private const int NamesAt = 116;

    /// <summary>The status of the file at <paramref name="path"/>, or null if it isn't there or can't be reached.</summary>
    public static FileStatus? Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (OperatingSystem.IsWindows())
        {
            return File.Exists(path)
                ? new FileStatus((File.GetAttributes(path) & (FileAttributes.Device | FileAttributes.Directory)) == 0, UnixFileMode.None, 0, 0, 1)
                : null;
        }
        var status = new byte[StatusSize];
        return Stat(path, status) == 0 ? Read(status) : null;
    }

    /// <summary>The status of an open file, or null if the system won't say.</summary>
    public static FileStatus? Of(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (OperatingSystem.IsWindows())
            return new FileStatus(true, UnixFileMode.None, 0, 0, 1);
        var status = new byte[StatusSize];
        return FStat(handle, status) == 0 ? Read(status) : null;
    }

    private static FileStatus Read(byte[] status)
    {
        var mode = BitConverter.ToInt32(status, ModeAt);
        return new FileStatus(
            (mode & TypeMask) == Regular,
            (UnixFileMode)(mode & PermissionMask),
            BitConverter.ToUInt32(status, UserAt),
            BitConverter.ToUInt32(status, GroupAt),
            BitConverter.ToInt32(status, NamesAt));
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Stat", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Stat(string path, byte[] status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_FStat")]
    private static extern int FStat(SafeFileHandle handle, byte[] status);
}

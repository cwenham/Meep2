using System.Runtime.Versioning;

namespace Meep2.Shared;

/// <summary>
/// Folders and files kept to the user who runs Meep (S7): <c>~/.meep</c> and what's in it, such as detached pipelines'
/// logs and learned trees, which can hold private text. A plugin that keeps files in Meep's folder can use it too. On
/// Windows, folders keep the permissions they inherit.
/// </summary>
public static class PrivateFolders
{
    /// <summary>Read, write and search for the user alone: 700.</summary>
    public const UnixFileMode Folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Read and write for the user alone: 600.</summary>
    public const UnixFileMode File = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Makes a folder of Meep's, and any folders above it that aren't there yet, readable by the user alone, and
    /// narrows the folder itself if it's there already and others can reach into it. Returns the folder.
    /// </summary>
    public static string Create(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var full = Path.GetFullPath(folder);
        if (Directory.Exists(full))
            Narrow(full);
        else
            CreateMissing(full);
        return full;
    }

    /// <summary>
    /// Makes a folder, and any above it that aren't there yet, readable by the user alone, and leaves those that are there
    /// as they are, for a folder that isn't Meep's own.
    /// </summary>
    public static void CreateMissing(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var full = Path.GetFullPath(folder);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(full);
            return;
        }

        // Each missing folder is made with the mode, since Directory.CreateDirectory gives it only to the last.
        var missing = new Stack<string>();
        for (var at = full; !Directory.Exists(at); at = Path.GetDirectoryName(at)!)
        {
            missing.Push(at);
            if (Path.GetDirectoryName(at) is null)
                break;
        }
        while (missing.TryPop(out var make))
            Directory.CreateDirectory(make, Folder);
    }

    /// <summary>
    /// What a folder of Meep's may also allow without being narrowed: its group may pass through it (710), but not list
    /// or change it. The daemon gives its folders that when <c>socket-group</c> shares its socket, so the group can reach
    /// the socket by name and nothing else.
    /// </summary>
    public const UnixFileMode Passable = Folder | UnixFileMode.GroupExecute;

    /// <summary>
    /// Narrows a folder that's there already to the user alone (700) if others can list it, change it or pass through
    /// it, other than its group passing through (<see cref="Passable"/>). Returns whether it did. Does nothing on
    /// Windows, or if the folder isn't there.
    /// </summary>
    public static bool Narrow(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (OperatingSystem.IsWindows() || !Directory.Exists(folder))
            return false;
        if ((System.IO.File.GetUnixFileMode(folder) & ~Passable) == 0)
            return false;
        System.IO.File.SetUnixFileMode(folder, Folder);
        return true;
    }

    /// <summary>
    /// Whether anyone but the user, and root, can read a file: its mode lets them, and they can pass through every folder
    /// above it. A group that's the user's own, with no other members, counts as the user, as in
    /// <see cref="OthersCanWrite"/>. False on Windows, and for a file that isn't there.
    /// </summary>
    public static bool OthersCanRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() || !System.IO.File.Exists(full))
            return false;
        if (!OthersMay(full, UnixFileMode.GroupRead, UnixFileMode.OtherRead))
            return false;
        for (var folder = Path.GetDirectoryName(full); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (!OthersMay(folder, UnixFileMode.GroupExecute, UnixFileMode.OtherExecute))
                return false;
        }
        return true;
    }

    // Whether a file or folder's mode gives its group, if anyone else is in it, or everyone, something.
    [UnsupportedOSPlatform("windows")]
    private static bool OthersMay(string path, UnixFileMode group, UnixFileMode other)
    {
        var mode = System.IO.File.GetUnixFileMode(path);
        return (mode & other) != 0 || ((mode & group) != 0 && !UserPrivateGroups.IsOwnersAlone(path));
    }

    /// <summary>
    /// Whether anyone but the user can change a file or folder, as OpenSSH asks of what it trusts. One its group can
    /// write to is still the user's alone if it's theirs and the group is their own, with no other members, as
    /// Debian's OpenSSH allows, since Debian gives each user a group of their own and a umask of 002 (Q284).
    /// </summary>
    public static bool OthersCanWrite(string path)
    {
        if (OperatingSystem.IsWindows())
            return false;
        var mode = System.IO.File.GetUnixFileMode(path);
        if ((mode & UnixFileMode.OtherWrite) != 0)
            return true;
        return (mode & UnixFileMode.GroupWrite) != 0 && !UserPrivateGroups.IsOwnersAlone(path);
    }

    /// <summary>
    /// Why <paramref name="path"/> isn't the user's alone, as a clause ("it belongs to someone else"), or null if it is:
    /// it belongs to the user Meep runs as and nobody else can change it (<see cref="OthersCanWrite"/>), and so for
    /// every folder above it, up to the root, as OpenSSH asks of <c>authorized_keys</c> (Q320), except that a folder may
    /// be root's, and a sticky folder, such as <c>/tmp</c>, may be anyone's, since only a file's owner can replace it there.
    /// </summary>
    public static string? WhyNotUsersAlone(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (OperatingSystem.IsWindows())
            return null;
        var full = System.IO.Path.GetFullPath(path);
        if (!UserPrivateGroups.IsUsers(full))
            return "it belongs to someone else";
        if (OthersCanWrite(full))
            return "it can be changed by others";
        for (var folder = System.IO.Path.GetDirectoryName(full); folder is not null; folder = System.IO.Path.GetDirectoryName(folder))
        {
            var mode = System.IO.File.GetUnixFileMode(folder);
            if ((mode & UnixFileMode.StickyBit) != 0)
                continue;
            if (!UserPrivateGroups.IsUsersOrRoots(folder))
                return $"the folder {folder} belongs to someone else";
            if (OthersCanWrite(folder))
                return $"the folder {folder} can be changed by others";
        }
        return null;
    }

    /// <summary>Options for a new file that only the user can read and write, appended to or created.</summary>
    public static FileStreamOptions NewFile(FileMode mode) => OperatingSystem.IsWindows()
        ? new FileStreamOptions { Mode = mode, Access = FileAccess.Write }
        : new FileStreamOptions { Mode = mode, Access = FileAccess.Write, UnixCreateMode = File };
}

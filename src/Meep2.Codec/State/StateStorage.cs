namespace Meep2.Codec.State;

/// <summary>What a state folder is kept on, where that changes how it should be written (state-store.md, "Wear").</summary>
public static class StateStorage
{
    /// <summary>
    /// Whether <paramref name="path"/> is on an SD card or eMMC, as a Raspberry Pi's is: on Linux, a file system on an
    /// <c>mmcblk</c> device. Such cards wear with what's written, so state is written less often there. False anywhere
    /// it can't tell, and on other systems.
    /// </summary>
    public static bool IsOnSdCard(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsLinux())
            return false;
        try
        {
            return DeviceOf(Path.GetFullPath(path), File.ReadAllLines("/proc/self/mountinfo")) is { } device
                && BlockName(device) is { } name
                && name.StartsWith("mmcblk", StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The device ("179:2") of the file system <paramref name="path"/> is on, from the lines of
    /// <c>/proc/self/mountinfo</c>: the one mounted at the longest folder that holds it. Null if none is.
    /// </summary>
    internal static string? DeviceOf(string path, IEnumerable<string> mountinfo)
    {
        string? device = null;
        var longest = -1;
        foreach (var line in mountinfo)
        {
            // ID, parent ID, major:minor, root, mount point, ...
            var fields = line.Split(' ');
            if (fields.Length < 5)
                continue;
            var mountPoint = Unescape(fields[4]);
            if (mountPoint.Length <= longest || !Holds(mountPoint, path))
                continue;
            longest = mountPoint.Length;
            device = fields[2];
        }
        return device;
    }

    // Whether a folder holds a path, or is it.
    private static bool Holds(string folder, string path) =>
        folder == "/" || path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

    // mountinfo writes a space, tab, newline or backslash in a path as \ and three octal digits.
    private static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
            return field;
        var text = new System.Text.StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && field.AsSpan(i + 1, 3).IndexOfAnyExcept("01234567") < 0)
            {
                text.Append((char)Convert.ToInt32(field.Substring(i + 1, 3), 8));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }
        return text.ToString();
    }

    // The block device's name for a major:minor, such as mmcblk0p2, from where /sys/dev/block links it to.
    private static string? BlockName(string device)
    {
        var link = new FileInfo($"/sys/dev/block/{device}").LinkTarget;
        return link is null ? null : Path.GetFileName(link.TrimEnd('/'));
    }
}

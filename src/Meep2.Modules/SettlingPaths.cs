namespace Meep2.Modules;

/// <summary>
/// Paths something happened to, each held until it has been quiet for <c>settle</c>, so a burst of writes to a file is
/// looked at once (watch.md, Q472). A path that never goes quiet, such as a log being written to all the time, is let
/// through once <c>max-wait</c> has passed since it was first marked.
/// </summary>
internal sealed class SettlingPaths(TimeSpan settle, TimeSpan maxWait)
{
    private readonly Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)> _paths = new(StringComparer.Ordinal);

    /// <summary>How many paths are waiting.</summary>
    public int Count => _paths.Count;

    /// <summary>Notes that something happened to <paramref name="path"/> at <paramref name="now"/>.</summary>
    public void Mark(string path, DateTimeOffset now) =>
        _paths[path] = _paths.TryGetValue(path, out var times) ? (times.First, now) : (now, now);

    /// <summary>When the next path will be due, or null if none is waiting.</summary>
    public DateTimeOffset? NextDue()
    {
        DateTimeOffset? next = null;
        foreach (var times in _paths.Values)
        {
            var due = Due(times);
            if (next is null || due < next)
                next = due;
        }
        return next;
    }

    /// <summary>Takes out the paths due by <paramref name="now"/>, in order.</summary>
    public IReadOnlyList<string> TakeDue(DateTimeOffset now)
    {
        var due = _paths.Where(entry => Due(entry.Value) <= now).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToList();
        foreach (var path in due)
            _paths.Remove(path);
        return due;
    }

    private DateTimeOffset Due((DateTimeOffset First, DateTimeOffset Last) times)
    {
        var quiet = times.Last + settle;
        var latest = times.First + maxWait;
        return quiet < latest ? quiet : latest;
    }
}

/// <summary>The size and time of last change Watch saw for each file it watches, to tell a change from a repeated event.</summary>
internal sealed class FileSnapshot
{
    private readonly Dictionary<string, FileState> _files = new(StringComparer.Ordinal);

    /// <summary>How many files it knows.</summary>
    public int Count => _files.Count;

    /// <summary>The paths it knows, in order.</summary>
    public IEnumerable<string> Paths => _files.Keys.Order(StringComparer.Ordinal);

    /// <summary>The paths it knows in <paramref name="folder"/> or folders under it.</summary>
    public IReadOnlyList<string> Under(string folder)
    {
        var prefix = folder.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
        return [.. _files.Keys.Where(path => path.StartsWith(prefix, StringComparison.Ordinal))];
    }

    public bool TryGet(string path, out FileState state) => _files.TryGetValue(path, out state);

    public void Set(string path, FileState state) => _files[path] = state;

    public bool Remove(string path, out FileState state) => _files.Remove(path, out state);
}

/// <summary>A file's size, in bytes, and when it last changed, in UTC.</summary>
internal readonly record struct FileState(long Size, DateTimeOffset Modified)
{
    /// <summary>The state of the file at <paramref name="path"/>, or null if there's no file there.</summary>
    public static FileState? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileState(info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

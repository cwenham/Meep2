using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// The files a <see cref="Watch"/> names, written as a permission's file scope is (watch.md, Q470): parts separated by
/// <c>/</c>, <c>*</c> for any run of characters in a part, <c>?</c> for any one, and a part that is only <c>**</c> for
/// any number of parts. A folder named without wildcards means every file under it; a file, that file alone.
/// </summary>
internal sealed class WatchPattern
{
    private readonly PermissionScope _scope;
    private readonly bool _hidden;

    private WatchPattern(string root, string pattern, bool recursive, bool hidden, bool isFile = false)
    {
        IsFile = isFile;
        Root = root;
        Pattern = pattern;
        Recursive = recursive;
        _hidden = hidden;
        _scope = PermissionScope.Parse(pattern);
    }

    /// <summary>The folder watched: the pattern's start, up to its first part with a wildcard.</summary>
    public string Root { get; }

    /// <summary>The whole pattern, with <c>~</c> expanded, matched against each file's full path.</summary>
    public string Pattern { get; }

    /// <summary>Whether it names one file alone, rather than those in a folder.</summary>
    public bool IsFile { get; }

    /// <summary>What must be readable to watch it: the one file, or the folder its files are looked for in.</summary>
    public string Demanded => IsFile ? Pattern : Root;

    /// <summary>Whether files in folders under <see cref="Root"/> can match, so the watch reaches into them.</summary>
    public bool Recursive { get; }

    /// <summary>Reads what Watch was given. <paramref name="hidden"/> lets files and folders whose names start with <c>.</c> match.</summary>
    /// <exception cref="FormatException">It can't be a pattern, such as one with a <c>..</c> part.</exception>
    public static WatchPattern Parse(string written, bool hidden)
    {
        ArgumentNullException.ThrowIfNull(written);
        var full = Paths.Expand(written).Replace('\\', '/').TrimEnd('/');
        if (full.Length == 0)
            full = "/";
        var parts = full.Split('/');
        var first = Array.FindIndex(parts, part => part.AsSpan().IndexOfAny('*', '?') >= 0);
        if (first < 0)
        {
            // No wildcards: a folder means everything under it; anything else is one file, there or not yet.
            return Directory.Exists(full)
                ? new WatchPattern(full, full == "/" ? "/**" : full + "/**", recursive: true, hidden)
                : new WatchPattern(Path.GetDirectoryName(full) ?? "/", full, recursive: false, hidden: true, isFile: true);
        }
        var root = first <= 1 ? "/" : string.Join('/', parts[..first]);
        var recursive = parts.Length - first > 1 || parts[first..].Contains("**");
        return new WatchPattern(root, full, recursive, hidden);
    }

    /// <summary>The files a path names, for looking up the marks on them before any is watched.</summary>
    public static FilePlace PlaceOf(string written)
    {
        try
        {
            return FilePlace.Of(Parse(written, hidden: true).Pattern);
        }
        catch (FormatException)
        {
            return FilePlace.Unknown; // the module says what's wrong with it
        }
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/>, a full path, is one of those watched. The temporary files Meep makes
    /// while it replaces a file whole never are, hidden files watched or not.
    /// </summary>
    public bool Matches(string path)
    {
        if (WholeFile.IsTemporary(path))
            return false;
        var relative = Relative(path);
        if (relative is null)
            return false;
        if (!_hidden && relative.Split('/').Any(part => part.StartsWith('.')))
            return false;
        return _scope.Matches(path.Replace('\\', '/'));
    }

    /// <summary>Whether Watch should look inside the folder at <paramref name="path"/> for files that match.</summary>
    public bool Enters(string path)
    {
        if (!Recursive)
            return false;
        var relative = Relative(path);
        return relative is not null && (_hidden || !relative.Split('/').Any(part => part.StartsWith('.')));
    }

    /// <summary>The path relative to <see cref="Root"/>, with <c>/</c> between its parts, or null if it's outside it.</summary>
    public string? Relative(string path)
    {
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        if (relative == "." || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;
        return relative;
    }

    /// <summary>The files under <paramref name="folder"/> (the root, or a folder in it) that match, in order of their paths.</summary>
    public IEnumerable<string> FilesUnder(string folder)
    {
        if (!Directory.Exists(folder))
            return [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = Recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };
        try
        {
            return Directory.EnumerateFiles(folder, "*", options).Where(Matches).Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It went away, or can't be read, while being listed: what's there will be looked at again on the next event.
            return [];
        }
    }
}

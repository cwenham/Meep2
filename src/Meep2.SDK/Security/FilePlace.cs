namespace Meep2.SDK.Security;

/// <summary>
/// The file, or the files, that a module reads or writes, as far as its line says before any message comes: what it says to
/// have the marks on them looked up (<c>meep mark</c>; sensitivity.md, Q841, Q937). See
/// <see cref="Modules.IReadsFiles{TParameters}"/> and <see cref="Exit.Disk(FilePlace, string, bool)"/>.
/// </summary>
public readonly record struct FilePlace
{
    private FilePlace(FilePlaceKind kind, string text, bool isDatabase = false) => (Kind, Text, IsDatabase) = (kind, text, isDatabase);

    /// <summary>How <see cref="Text"/> names it.</summary>
    public FilePlaceKind Kind { get; }

    /// <summary>The path, the start of it, or a database's name, as <see cref="Kind"/> says.</summary>
    public string Text
    {
        get => field ?? "";
    }

    /// <summary>Whether it's a database, so a mark on it is made with <c>meep mark database</c>.</summary>
    public bool IsDatabase { get; }

    /// <summary>It isn't known until a message comes, or there's no file.</summary>
    public static FilePlace Unknown => default;

    /// <summary>
    /// The file at <paramref name="path"/>, or the files it matches, where <c>*</c>, <c>?</c> and <c>**</c> are as in a
    /// permission's scope. A leading <c>~</c> is the home folder, and a relative path starts from the current one.
    /// </summary>
    public static FilePlace Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length == 0 ? Unknown : new(FilePlaceKind.Path, path);
    }

    /// <summary>
    /// A file whose path is worked out for each message, but starts with <paramref name="start"/>, such as
    /// <c>~/notes/</c>: one somewhere in the folder that names.
    /// </summary>
    public static FilePlace StartingWith(string start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return start.Length == 0 ? Unknown : new(FilePlaceKind.Start, start);
    }

    /// <summary>The file a computed path names, as far as the pipeline wrote it.</summary>
    /// <param name="path">The path.</param>
    /// <param name="root">The folder a relative path starts from, or null for the current one.</param>
    public static FilePlace Of(Modules.Computed<string> path, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var written = path.WrittenStart;
        if (root is not null && !Path.IsPathRooted(written) && !written.StartsWith('~'))
            written = Path.Join(root, written);
        return path.ReadsMessage ? StartingWith(written) : Of(written);
    }

    /// <summary>A database in Meep's folder, by its name, or the pipeline's own if that's empty.</summary>
    public static FilePlace Database(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new(FilePlaceKind.Database, name, isDatabase: true);
    }

    /// <summary>A database anywhere else, by its file.</summary>
    public static FilePlace DatabaseFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new(FilePlaceKind.Path, path, isDatabase: true);
    }
}

/// <summary>How a <see cref="FilePlace"/> names its files.</summary>
public enum FilePlaceKind
{
    /// <summary>It doesn't: nothing is known of them.</summary>
    Unknown = 0,

    /// <summary>By a path, which may have wildcards.</summary>
    Path,

    /// <summary>By how the path starts, with the rest worked out for each message.</summary>
    Start,

    /// <summary>By the name of a database in Meep's folder; empty for the pipeline's own.</summary>
    Database,
}

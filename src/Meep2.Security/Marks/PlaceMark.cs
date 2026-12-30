using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Shared;

namespace Meep2.Security;

/// <summary>What a <see cref="PlaceMark"/> is on.</summary>
public enum MarkKind
{
    /// <summary>A database, one of Meep's own by name or any other by its file.</summary>
    Database,

    /// <summary>Files, by a path or a pattern of paths.</summary>
    Files,
}

/// <summary>
/// How sensitive a database, or some files, are, as someone has said with <c>meep mark</c>, or a pipeline with
/// <c>sensitive-databases</c> or <c>sensitive-files</c> (sensitivity.md, Q841, Q937). What's read from them is at least that
/// sensitive, and nothing more sensitive is written to them.
/// </summary>
/// <remarks>
/// It's on the files themselves, so it holds however a pipeline names them. It isn't part of them, so a copy, or one moved
/// somewhere else, hasn't got it.
/// </remarks>
public sealed class PlaceMark
{
    // SQLite keeps some of a database's rows in files beside it for a while.
    private static readonly string[] s_beside = ["", "-wal", "-shm", "-journal"];

    private readonly string[] _patterns;

    private PlaceMark(MarkKind kind, string named, Sensitivity level, string[] patterns) => (Kind, Named, Level, _patterns) = (kind, named, level, patterns);

    /// <summary>Whether it's on a database or on files.</summary>
    public MarkKind Kind { get; }

    /// <summary>What it's on: the name of a database in Meep's folder, or a path, in full.</summary>
    public string Named { get; }

    /// <summary>How sensitive that is: delicate or above.</summary>
    public Sensitivity Level { get; }

    /// <summary>As <c>meep mark</c> takes it: <c>database shop compromising</c>.</summary>
    public override string ToString() => $"{NameOf(Kind)} {Named} {SensitivityLevels.NameOf(Level)}";

    /// <summary>The word <c>meep mark</c> has for a kind.</summary>
    public static string NameOf(MarkKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>
    /// A mark on a database: one in Meep's folder if <paramref name="named"/> is a name, or a file if it has a <c>/</c>.
    /// </summary>
    /// <param name="named">The name or the path.</param>
    /// <param name="level">How sensitive it is.</param>
    /// <param name="meepFolder">Meep's folder.</param>
    /// <param name="from">The folder a relative path starts from.</param>
    /// <exception cref="FormatException">It can't be marked so, saying why.</exception>
    public static PlaceMark Database(string named, Sensitivity level, string meepFolder, string from)
    {
        ArgumentNullException.ThrowIfNull(named);
        if (IsPath(named))
        {
            var path = FullPath(named, from);
            return new(MarkKind.Database, path, Checked(level), [.. s_beside.Select(beside => path + beside)]);
        }
        try
        {
            DatabaseNames.Check(named);
        }
        catch (ArgumentException exception)
        {
            throw new FormatException($"{exception.Message.Split(" (Parameter")[0].Replace("Use file= for a database somewhere else.", "Give a path, with a / in it, for a database somewhere else.", StringComparison.Ordinal)}", exception);
        }
        var file = DatabaseNames.FileOf(meepFolder, named);
        return new(MarkKind.Database, named, Checked(level), [.. s_beside.Select(beside => file + beside)]);
    }

    /// <summary>
    /// A mark on the files a path or a pattern names, where <c>*</c>, <c>?</c> and <c>**</c> are as in a permission's scope. One
    /// that's a folder means everything in it.
    /// </summary>
    /// <param name="pattern">The path or the pattern.</param>
    /// <param name="level">How sensitive they are.</param>
    /// <param name="from">The folder a relative path starts from.</param>
    /// <exception cref="FormatException">They can't be marked so, saying why.</exception>
    public static PlaceMark Files(string pattern, Sensitivity level, string from)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var path = FullPath(pattern, from);
        return new(MarkKind.Files, path, Checked(level), path.EndsWith("/**", StringComparison.Ordinal) ? [path] : [path, path.TrimEnd('/') + "/**"]);
    }

    /// <summary>Why nothing can be marked at a level, or empty if it can.</summary>
    public static string WhyNot(Sensitivity level) => level switch
    {
        Sensitivity.Benign => "A mark says that something is sensitive, and benign says that it isn't. What has no mark can go anywhere already. To say that what a line reads is benign, write @sensitivity=benign on the line.",
        Sensitivity.Unmarked => "Unmarked means that nobody has said how sensitive something is. To take a mark away, use meep mark remove.",
        _ => "",
    };

    /// <summary>Whether what a database is given by is a path to its file, rather than its name in Meep's folder.</summary>
    public static bool IsPath(string named)
    {
        ArgumentNullException.ThrowIfNull(named);
        return named.AsSpan().IndexOfAny('/', '\\') >= 0;
    }

    /// <summary>Whether it's on the same thing as <paramref name="other"/>, whatever their levels.</summary>
    public bool IsOnSameAs(PlaceMark other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Kind == other.Kind && Marks.Comparable(Named) == Marks.Comparable(other.Named);
    }

    /// <summary>The file it's on, or the pattern: for a database in Meep's folder, its file there.</summary>
    public string Path => _patterns[0];

    /// <summary>The scopes it covers, in the form that <see cref="Marks"/> compares files in.</summary>
    internal IEnumerable<PermissionScope> Scopes() =>
        _patterns.Select(pattern => PermissionScope.TryParse(Marks.Comparable(RealPaths.OfPattern(pattern)))).OfType<PermissionScope>();

    private static Sensitivity Checked(Sensitivity level) => WhyNot(level) is { Length: > 0 } why ? throw new FormatException(why) : level;

    // A path in full, with / between its parts, that a scope can be made of.
    private static string FullPath(string path, string from)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new FormatException("There's no path there to mark.");
        var full = System.IO.Path.GetFullPath(HomeFolder.Expand(path.Trim()), from);
        if (OperatingSystem.IsWindows())
            full = full.Replace('\\', '/');
        if (full.Length > 1)
            full = full.TrimEnd('/');
        return PermissionScope.TryParse(full) is null ? throw new FormatException($"{path} isn't a path that can be marked.") : full;
    }
}

using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Security;
using Meep2.Shared;

namespace Meep2.Runtime;

/// <summary>
/// How sensitive the files and databases that a pipeline's modules name are marked as (sensitivity.md, Q841, Q937): the
/// marks that hold for it, and which file each name stands for in it.
/// </summary>
/// <param name="Options">The pipeline's settings: its marks, its database and Meep's folder.</param>
/// <param name="Pipeline">Its name, which its own database is named after.</param>
public readonly record struct MarkedPlaces(PipelineOptions Options, string Pipeline)
{
    /// <summary>How sensitive what's read from a file is, as it's marked, or unmarked.</summary>
    public Sensitivity Of(string path) => Options.Marks.Current.Of(path);

    /// <summary>
    /// How sensitive the files that a line reads are marked as, as far as it says before any message comes: what they all are
    /// at least, and what some may be.
    /// </summary>
    public MarkedRange Among(FilePlace files) => Pattern(files) is { Length: > 0 } pattern ? Options.Marks.Current.Among(pattern) : MarkedRange.Unmarked;

    /// <summary>Whether any place is marked <c>benign</c>, where even an unmarked message may not be written.</summary>
    public bool AnyPublic => Options.Marks.Current.AnyPublic;

    /// <summary>
    /// The most sensitive thing that may be written to the one file a module is writing, as it's marked
    /// (<see cref="MarksSource.LimitOf"/>); or unmarked if it has no mark, or isn't known.
    /// </summary>
    public Sensitivity LimitOf(FilePlace file) => file.Kind == FilePlaceKind.Start ? Sensitivity.Unmarked
        : Path(file) is { Length: > 0 } path ? Options.Marks.LimitOf(path) : Sensitivity.Unmarked;

    /// <summary>The same for the files a line writes, as far as it says before any message comes: the lowest limit any has, and the highest.</summary>
    public MarkedRange LimitAmong(FilePlace files) => Pattern(files) is { Length: > 0 } pattern ? Options.Marks.LimitAmong(pattern) : MarkedRange.Unmarked;

    /// <summary>
    /// What <c>meep mark</c> calls a file: <c>database shop</c>, <c>database ~/data/shop.db</c>, <c>files ~/notes/a.md</c>; or empty
    /// if it isn't known.
    /// </summary>
    public string Naming(FilePlace file) => file.Kind switch
    {
        FilePlaceKind.Path => $"{(file.IsDatabase ? "database" : "files")} {Quoted(file.Text)}",
        FilePlaceKind.Database => $"database {Quoted(NameOf(file))}",
        _ => "",
    };

    /// <summary>The name of a database in Meep's folder: the one given, or the pipeline's own.</summary>
    public string NameOf(FilePlace database) => database.Text.Length > 0 ? database.Text : Options.Database ?? DatabaseNames.For(Pipeline);

    // The path a place is written by, or empty for a database in a pipeline with no Meep folder, or a place that isn't known.
    private string Path(FilePlace file) => file.Kind switch
    {
        FilePlaceKind.Database => Options.MeepFolder is { } folder ? DatabaseNames.FileOf(folder, NameOf(file)) : "",
        _ => file.Text,
    };

    // The files it may be, as a pattern in full: for a path that's worked out for each message, any in the folder that its
    // fixed start names.
    private string Pattern(FilePlace files)
    {
        if (Path(files) is not { Length: > 0 } path)
            return "";
        var start = files.Kind == FilePlaceKind.Start;
        if (start)
        {
            var slash = path.LastIndexOfAny(['/', System.IO.Path.DirectorySeparatorChar]);
            path = slash < 0 ? "." : path[..(slash + 1)];
        }
        var full = System.IO.Path.GetFullPath(HomeFolder.Expand(path));
        return start ? $"{full.TrimEnd('/')}/**" : full;
    }

    // As a shell takes it. A ~ outside the quotes is still the home folder.
    private static string Quoted(string text) => text.All(c => char.IsLetterOrDigit(c) || c is '/' or '~' or '.' or '-' or '_') ? text : $"\"{text}\"";
}

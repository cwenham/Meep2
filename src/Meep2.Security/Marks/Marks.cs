using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Security;

/// <summary>
/// The marks on databases and files (<see cref="PlaceMark"/>), and what they say of any one file: the highest of those on it.
/// </summary>
/// <remarks>
/// Files are compared by their real paths, with links followed (<see cref="RealPaths"/>), and ignoring case and how accents
/// are written where the file system does, so no other way of writing a path gets round a mark.
/// </remarks>
public sealed class Marks
{
    // A file's level is asked for with each message, and its path rarely changes, so it's worked out once a second at most.
    private const int MostKept = 4096;
    private readonly ConcurrentDictionary<string, (Sensitivity Level, bool IsPublic, long Until)> _known = new(StringComparer.Ordinal);

    /// <summary>These marks.</summary>
    public Marks(IEnumerable<PlaceMark> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        All = [.. all];
        AnyPublic = All.Any(mark => mark.Level == Sensitivity.Benign);
    }

    /// <summary>No marks at all.</summary>
    public static Marks None { get; } = new([]);

    /// <summary>Each mark, in the order they were made.</summary>
    public IReadOnlyList<PlaceMark> All { get; }

    /// <summary>These marks and <paramref name="more"/>, the higher winning where both are on a file.</summary>
    public Marks And(Marks more)
    {
        ArgumentNullException.ThrowIfNull(more);
        return more.All.Count == 0 ? this : All.Count == 0 ? more : new([.. All, .. more.All]);
    }

    /// <summary>Whether any of them is <c>benign</c>, for a place that's public.</summary>
    public bool AnyPublic { get; }

    /// <summary>
    /// How sensitive what's read from the file at <paramref name="path"/> is, as it's marked, or unmarked. A <c>benign</c>
    /// mark says nothing of that, since other programs write there too (Q971).
    /// </summary>
    public Sensitivity Of(string path) => Find(path).Level;

    /// <summary>
    /// The most sensitive thing that may be written to the file at <paramref name="path"/>, as it's marked, or unmarked if it
    /// has no mark. A <c>benign</c> mark counts over any other: what's in a public place is public (Q974).
    /// </summary>
    public Sensitivity LimitOf(string path) => Find(path) is var (level, isPublic) && isPublic ? Sensitivity.Benign : level;

    private (Sensitivity Level, bool IsPublic) Find(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (All.Count == 0)
            return (Sensitivity.Unmarked, false);
        var now = Stopwatch.GetTimestamp();
        if (_known.TryGetValue(path, out var known) && now < known.Until)
            return (known.Level, known.IsPublic);
        var real = Comparable(RealPaths.Of(path));
        var (level, isPublic) = (Sensitivity.Unmarked, false);
        foreach (var mark in All)
        {
            if ((mark.Level > level || mark.Level == Sensitivity.Benign) && mark.Scopes().Any(scope => scope.Matches(real)))
            {
                isPublic |= mark.Level == Sensitivity.Benign;
                level = SensitivityLevels.Highest(level, mark.Level);
            }
        }
        if (_known.Count >= MostKept)
            _known.Clear();
        _known[path] = (level, isPublic, now + Stopwatch.Frequency);
        return (level, isPublic);
    }

    /// <summary>
    /// How sensitive the files that <paramref name="pattern"/> matches are marked as: what all of them are at least, and
    /// what some may be. A pattern with no wildcards is one file.
    /// </summary>
    public MarkedRange Among(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var range = MarkedRange.Unmarked;
        if (All.Count == 0 || PermissionScope.TryParse(Comparable(RealPaths.OfPattern(pattern))) is not { } files)
            return range;
        foreach (var mark in All)
        {
            var scopes = mark.Scopes().ToList();
            if (scopes.Exists(scope => scope.Contains(files)))
                range = range with { Least = SensitivityLevels.Highest(range.Least, mark.Level) };
            if (scopes.Exists(scope => scope.Meets(files)))
                range = range with { Most = SensitivityLevels.Highest(range.Most, mark.Level) };
        }
        return range with { Most = SensitivityLevels.Highest(range.Least, range.Most) };
    }

    /// <summary>
    /// What may be written to the files that <paramref name="pattern"/> matches, as <see cref="LimitOf"/> has it: the lowest
    /// limit any has, and the highest. If only some of them may be in a public place, that isn't counted.
    /// </summary>
    public MarkedRange LimitAmong(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return AnyPublic && PermissionScope.TryParse(Comparable(RealPaths.OfPattern(pattern))) is { } files
            && All.Any(mark => mark.Level == Sensitivity.Benign && mark.Scopes().Any(scope => scope.Contains(files)))
            ? new(Sensitivity.Benign, Sensitivity.Benign)
            : Among(pattern);
    }

    // A path as it's compared with others: the same for every way of writing it that this system takes for the same file.
    internal static string Comparable(string path)
    {
        if (OperatingSystem.IsWindows())
            path = path.Replace('\\', '/');
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? path.Normalize(NormalizationForm.FormC).ToUpperInvariant() : path;
    }
}

/// <summary>How sensitive some files are marked as.</summary>
/// <param name="Least">What every one of them is marked as, at least; unmarked if some may have no mark.</param>
/// <param name="Most">The highest that any of them may be marked as.</param>
public readonly record struct MarkedRange(Sensitivity Least, Sensitivity Most)
{
    /// <summary>None of them has a mark.</summary>
    public static MarkedRange Unmarked => new(Sensitivity.Unmarked, Sensitivity.Unmarked);
}

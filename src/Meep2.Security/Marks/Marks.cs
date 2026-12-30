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
    private readonly ConcurrentDictionary<string, (Sensitivity Level, long Until)> _known = new(StringComparer.Ordinal);

    /// <summary>These marks.</summary>
    public Marks(IEnumerable<PlaceMark> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        All = [.. all];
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

    /// <summary>How sensitive the file at <paramref name="path"/> is marked as, or unmarked.</summary>
    public Sensitivity Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (All.Count == 0)
            return Sensitivity.Unmarked;
        var now = Stopwatch.GetTimestamp();
        if (_known.TryGetValue(path, out var known) && now < known.Until)
            return known.Level;
        var real = Comparable(RealPaths.Of(path));
        var level = Sensitivity.Unmarked;
        foreach (var mark in All)
        {
            if (mark.Level > level && mark.Scopes().Any(scope => scope.Matches(real)))
                level = mark.Level;
        }
        if (_known.Count >= MostKept)
            _known.Clear();
        _known[path] = (level, now + Stopwatch.Frequency);
        return level;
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

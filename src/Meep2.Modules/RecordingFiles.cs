using System.Text;
using System.Text.RegularExpressions;
using Meep2.Codec;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// The recordings a <see cref="Record"/> module made: files its path matches, with each hole standing for any text
/// within one folder's name, that are recordings of its pipeline. What <c>keep=</c> and <c>max=</c> may delete (Q438).
/// </summary>
internal sealed class RecordingFiles
{
    // Stands for a hole while the path is resolved, then for any text in the pattern made from it.
    private const char Hole = '\u0001';

    private readonly string _base;
    private readonly Regex[] _segments;
    private readonly string _pipeline;

    /// <param name="pieces">A path's pieces as a message gave them; the pieces from the message become holes.</param>
    /// <param name="root">The module's <c>root=</c>.</param>
    /// <param name="pipeline">The pipeline's name, which a recording's header must have.</param>
    public RecordingFiles(IReadOnlyList<TextPiece> pieces, string? root, string pipeline)
    {
        var pattern = Paths.Resolve([.. pieces.Select(p => p.FromMessage ? new TextPiece(Hole.ToString(), true) : p)], root, anyPath: true);
        var parts = pattern.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var first = Array.FindIndex(parts, p => p.Contains(Hole, StringComparison.Ordinal));
        if (first < 0)
            first = parts.Length - 1;
        _base = string.Join(Path.DirectorySeparatorChar, parts[..first]);
        if (_base.Length == 0)
            _base = Path.DirectorySeparatorChar.ToString();
        _segments = [.. parts[first..].Select(Segment)];
        _pipeline = pipeline;
    }

    /// <summary>
    /// Deletes this module's recordings, oldest first, that are older than <paramref name="keep"/>, or while together
    /// they take more than <paramref name="max"/>; never one in <paramref name="open"/>. Returns why any it couldn't
    /// delete weren't.
    /// </summary>
    /// <param name="keep">How long ago a recording may last have been written, or null for no limit.</param>
    /// <param name="max">How many bytes the recordings may take together, or null for no limit.</param>
    /// <param name="now">The time, on the pipeline's clock.</param>
    /// <param name="open">The recordings being written, which are never deleted.</param>
    /// <param name="demand">Checks the pipeline may write the file, and throws if it may not.</param>
    public IEnumerable<string> Prune(TimeSpan? keep, long? max, DateTimeOffset now, IEnumerable<string> open, Action<string> demand)
    {
        var opened = open.ToHashSet(StringComparer.Ordinal);
        var files = Find().OrderBy(f => f.LastWriteTimeUtc).ToList();
        var total = files.Sum(f => f.Length);
        var problems = new List<string>();
        foreach (var file in files)
        {
            var old = keep is { } age && now.UtcDateTime - file.LastWriteTimeUtc > age;
            var over = max is { } limit && total > limit;
            if (!old && !over)
                continue;
            if (opened.Contains(file.FullName))
                continue;
            try
            {
                demand(file.FullName);
                var length = file.Length; // read before it's deleted, after which FileInfo can't find it
                file.Delete();
                total -= length;
            }
            catch (PermissionDeniedException exception)
            {
                problems.Add($"didn't delete {file.FullName}: {exception.Message}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add($"couldn't delete {file.FullName}: {exception.Message}");
            }
        }
        if (max is { } most && total > most && problems.Count == 0)
            problems.Add($"its recordings take {total:N0} bytes, more than max= allows, but only the one being written is left");
        return problems;
    }

    /// <summary>The recordings of this pipeline that the module's path matches.</summary>
    public IEnumerable<FileInfo> Find()
    {
        if (!Directory.Exists(_base))
            yield break;
        foreach (var path in Walk(_base, 0))
        {
            var file = new FileInfo(path);
            if (IsRecordingOf(file))
                yield return file;
        }
    }

    private IEnumerable<string> Walk(string folder, int depth)
    {
        var last = depth == _segments.Length - 1;
        IEnumerable<string> entries;
        try
        {
            entries = last ? Directory.EnumerateFiles(folder) : Directory.EnumerateDirectories(folder);
            entries = [.. entries];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var entry in entries)
        {
            if (!_segments[depth].IsMatch(Path.GetFileName(entry)))
                continue;
            if (last)
            {
                yield return entry;
            }
            else
            {
                foreach (var found in Walk(entry, depth + 1))
                    yield return found;
            }
        }
    }

    // Whether a file is a recording, whose first header names this pipeline.
    private bool IsRecordingOf(FileInfo file)
    {
        try
        {
            using var reader = RecordingReader.Open(file.FullName);
            return string.Equals(reader.Header.Pipeline, _pipeline, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is RecordingFormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Regex Segment(string segment)
    {
        var pattern = new StringBuilder("^");
        foreach (var part in segment.Split(Hole))
            pattern.Append(Regex.Escape(part)).Append(".*");
        pattern.Length -= 2;
        pattern.Append('$');
        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    }
}

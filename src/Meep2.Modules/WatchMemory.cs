using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// What <c>Watch existing=changed</c> remembers of each file between runs: its size and time of last change, once
/// everything made from its event has finished (changed.md, Q694, Q695, Q700).
/// </summary>
/// <param name="state">The module's state, which both of Watch's inflections keep under one name.</param>
/// <param name="limit">How many files to remember: as many as Watch watches.</param>
/// <param name="time">The pipeline's clock.</param>
internal sealed class WatchMemory(ModuleState state, int limit, TimeProvider time)
{
    /// <summary>
    /// How long a file no path watched matches is remembered, so a pattern mistyped, saved and put right doesn't bring
    /// every file up again (Q700).
    /// </summary>
    internal static readonly TimeSpan KeepUnmatched = TimeSpan.FromDays(30);

    private readonly RememberedOnFinish<string, WatchedFile> _files = new(state, state.Map<string, WatchedFile>("files"), carryOn: true);

    // Files no path watched matches, longest unmatched first: the first to go when there's no room.
    private Queue<string> _unmatched = new();

    /// <summary>The size and time a file was last reported with, or marked done with. False if it isn't known.</summary>
    public bool TryGet(string path, out FileState file)
    {
        var known = _files.TryGetLatest(path, out var remembered);
        file = known ? remembered!.File : default;
        return known;
    }

    /// <summary>A file was reported, and is remembered once that finishes. False if there's no room to.</summary>
    public bool Reported(string path, FileState file, Task<MessageOutcome> outcome)
    {
        if (!HasRoomFor(path))
            return false;
        _files.Passing(path, new WatchedFile(file, null), outcome);
        return true;
    }

    /// <summary>A file was reported gone, and is forgotten once that finishes.</summary>
    public void ReportedGone(string path, Task<MessageOutcome> outcome) => _files.Removing(path, outcome);

    /// <summary>Remembers a file now, as one marked done is. False if there's no room to.</summary>
    public bool Done(string path, FileState file)
    {
        if (!HasRoomFor(path))
            return false;
        _files.Remember(path, new WatchedFile(file, null));
        return true;
    }

    /// <summary>Forgets a file.</summary>
    public void Forget(string path) => _files.Forget(path);

    /// <summary>A file is matched by a path watched, so it isn't one waiting to be forgotten.</summary>
    public void Matched(string path)
    {
        if (_files.TryGetLatest(path, out var file) && file.UnmatchedSince is not null)
            _files.Update(path, file with { UnmatchedSince = null });
    }

    /// <summary>
    /// Goes through everything remembered: notes the files nothing watched matches, forgetting those unmatched for
    /// <see cref="KeepUnmatched"/>, and gives back the rest.
    /// </summary>
    public IReadOnlyList<string> Sort(Func<string, bool> matches)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var matched = new List<string>();
        var unmatched = new List<(string Path, DateTime Since)>();
        foreach (var (path, _) in _files.Remembered())
        {
            if (!_files.TryGetLatest(path, out var file))
                continue; // already reported gone
            if (matches(path))
            {
                Matched(path);
                matched.Add(path);
            }
            else if (file.UnmatchedSince is not { } since)
            {
                _files.Update(path, file with { UnmatchedSince = now });
                unmatched.Add((path, now));
            }
            else if (now - since >= KeepUnmatched)
            {
                _files.Forget(path);
            }
            else
            {
                unmatched.Add((path, since));
            }
        }
        _unmatched = new Queue<string>(unmatched.OrderBy(file => file.Since).Select(file => file.Path));
        matched.Sort(StringComparer.Ordinal);
        return matched;
    }

    // Whether another file can be remembered, letting go of unmatched ones first.
    private bool HasRoomFor(string path)
    {
        if (_files.TryGetLatest(path, out _))
            return true;
        while (_files.Count >= limit && _unmatched.TryDequeue(out var oldest))
        {
            if (_files.TryGetLatest(oldest, out var file) && file.UnmatchedSince is not null)
                _files.Forget(oldest);
        }
        return _files.Count < limit && state.Bytes < state.Limit;
    }
}

/// <summary>A file as <see cref="WatchMemory"/> keeps it.</summary>
/// <param name="File">Its size and time of last change.</param>
/// <param name="UnmatchedSince">Since when, in UTC, nothing watched has matched it, or null.</param>
internal sealed record WatchedFile(FileState File, DateTime? UnmatchedSince) : IStateEntry<WatchedFile>
{
    public static WatchedFile Read(StateReader reader) =>
        new(new FileState(reader.ReadInt64(), new DateTimeOffset(reader.ReadUtc() ?? default, TimeSpan.Zero)), reader.ReadUtc());

    public void Write(StateWriter writer)
    {
        writer.WriteInt64(File.Size);
        writer.WriteUtc(File.Modified.UtcDateTime);
        writer.WriteUtc(UnmatchedSince);
    }
}

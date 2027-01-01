using Meep2.Meeplang.Editing;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// Reloads a running pipeline whenever its file, or a file it includes, changes (goal 4), for <c>meep run --watch</c>
/// and <c>meep start --watch</c>. Editors save in bursts, and some by renaming a new file into place, so it waits for
/// the files to settle first. A file that's a symbolic link is followed to the file it leads to, and both are watched, so
/// a change to either counts, as does pointing the link elsewhere (whole-files.md).
/// </summary>
public sealed class PipelineWatcher : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, FileSystemWatcher> _folders = new(StringComparer.Ordinal);
    private readonly Timer _settle;
    private readonly Func<CancellationToken, Task<LiveChange>> _reload;
    private readonly Func<IEnumerable<string>> _files;
    private readonly Func<IEnumerable<string>> _templateFolders;
    private readonly Dictionary<string, FileSystemWatcher> _templateWatchers = new(StringComparer.Ordinal);
    private readonly Action<string> _log;
    private readonly string _name;
    private IReadOnlyCollection<string> _watched = [];
    private HashSet<string> _comparable = new(StringComparer.Ordinal); // what's watched, as the system's names are compared with it
    private int _disposed;

    /// <summary>Starts watching.</summary>
    /// <param name="path">The pipeline's file.</param>
    /// <param name="name">The pipeline's name, for what's logged.</param>
    /// <param name="reload">Reloads the pipeline from its file.</param>
    /// <param name="log">Told what each reload did, or why it couldn't.</param>
    /// <param name="includes">
    /// The files the pipeline includes or renders now, asked again after each reload, since they can change.
    /// </param>
    /// <param name="templateFolders">
    /// Folders where a template file added, removed or renamed changes what the pipeline can render (render.md, Q405),
    /// watched with their subfolders, asked again after each reload.
    /// </param>
    public PipelineWatcher(string path, string name, Func<CancellationToken, Task<LiveChange>> reload, Action<string> log, Func<IEnumerable<string>>? includes = null, Func<IEnumerable<string>>? templateFolders = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        _reload = reload;
        _log = log;
        _name = name;
        var main = Path.GetFullPath(path);
        _files = () => includes is null ? [main] : [main, .. includes().Select(Path.GetFullPath)];
        _templateFolders = templateFolders ?? (() => []);
        _settle = new Timer(_ => _ = ReloadAsync(), null, Timeout.Infinite, Timeout.Infinite);
        Refresh();
    }

    /// <summary>How long the files must be left alone before the pipeline is reloaded.</summary>
    public static TimeSpan Settle { get; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The files being watched now, with those their links lead to.</summary>
    public IReadOnlyCollection<string> Files
    {
        get
        {
            lock (_lock)
                return [.. _watched];
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_lock)
        {
            foreach (var watcher in _folders.Values.Concat(_templateWatchers.Values))
                watcher.Dispose();
            _folders.Clear();
            _templateWatchers.Clear();
        }
        _settle.Dispose();
    }

    /// <summary>The folders watched now, for tests.</summary>
    internal IReadOnlyCollection<string> Folders
    {
        get
        {
            lock (_lock)
                return [.. _folders.Keys];
        }
    }

    // Watches the folders the files are in, for the files that matter, and stops watching those it no longer needs.
    private void Refresh()
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _watched = _files().SelectMany(RealPaths.Trail).ToHashSet(StringComparer.Ordinal);
            _comparable = _watched.Select(RealPaths.Comparable).ToHashSet(StringComparer.Ordinal);
            var needed = _watched.Select(Path.GetDirectoryName).OfType<string>().ToHashSet(StringComparer.Ordinal);

            // Folders no watched file is in any more, as when an include was taken out, are let go (M4).
            foreach (var gone in _folders.Keys.Where(folder => !needed.Contains(folder)).ToList())
            {
                _folders[gone].Dispose();
                _folders.Remove(gone);
            }

            foreach (var folder in needed)
            {
                if (_folders.ContainsKey(folder) || !Directory.Exists(folder))
                    continue;
                var watcher = new FileSystemWatcher(folder)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Renamed += (sender, e) => Changed(sender, e);
                watcher.EnableRaisingEvents = true;
                _folders[folder] = watcher;
            }

            // Folders where a new template could be chosen: any template file added, removed or renamed there counts.
            var templateFolders = _templateFolders().Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _templateWatchers.Keys.Where(folder => !templateFolders.Contains(folder)).ToList())
            {
                _templateWatchers[gone].Dispose();
                _templateWatchers.Remove(gone);
            }
            foreach (var folder in templateFolders)
            {
                if (_templateWatchers.ContainsKey(folder) || !Directory.Exists(folder))
                    continue;
                var watcher = new FileSystemWatcher(folder, "*" + Meep2.Scripting.Templates.LiquidLibrary.Extension)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName,
                };
                watcher.Created += Settling;
                watcher.Deleted += Settling;
                watcher.Renamed += (sender, e) => Settling(sender, e);
                watcher.EnableRaisingEvents = true;
                _templateWatchers[folder] = watcher;
            }
        }
    }

    private void Settling(object sender, FileSystemEventArgs e)
    {
        try
        {
            _settle.Change(Settle, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Stopped watching meanwhile.
        }
    }

    private void Changed(object sender, FileSystemEventArgs e)
    {
        bool matters;
        lock (_lock)
            matters = IsWatched(e.FullPath) || (e is RenamedEventArgs renamed && IsWatched(renamed.OldFullPath));
        if (!matters)
            return;
        try
        {
            _settle.Change(Settle, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Stopped watching meanwhile.
        }
    }

    // The system gives a file's name as it is on disk, which may not be how the pipeline's path or a link has it.
    private bool IsWatched(string path) => _comparable.Contains(RealPaths.Comparable(path));

    private async Task ReloadAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            var change = await _reload(CancellationToken.None).ConfigureAwait(false);
            if (!change.Applied)
            {
                _log($"[{_name}] its file changed, but doesn't load, so it runs as it was:");
                foreach (var diagnostic in change.Diagnostics.Where(d => d.IsError))
                    _log($"  {diagnostic}");
            }
            else if (change.Report!.ChangedAnything || change.SettingsChanged)
            {
                _log($"[{_name}] reloaded: {HostedPipeline.Summary(change.Report)}");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log($"[{_name}] couldn't be reloaded: {exception.Message}");
        }
        Refresh(); // it may include other files now
    }
}

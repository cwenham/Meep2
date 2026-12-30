using System.Threading.Channels;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// The work both of Watch's inflections do (changed.md, Q791): watches files, and reports what happens to each once it
/// has been quiet for <c>settle</c>. <see cref="Watch"/>, a source, drives it from a loop of its own;
/// <see cref="FedWatch"/>, which takes messages, from its flushes. Only its driver may call it, one call at a time.
/// </summary>
/// <remarks>
/// It listens for the system's file events, and compares each settled file's size and time of last change with what it
/// saw before, so repeated or spurious events don't become messages. When the system says events were lost, and every
/// <c>poll</c> if set, it looks at every file again.
/// </remarks>
internal sealed class FileWatch : IDisposable
{
    // What the system's watchers tell the driver: a path something happened to, or null when events were lost.
    private readonly Channel<string?> _events = Channel.CreateUnbounded<string?>(new UnboundedChannelOptions { SingleReader = true });
    private readonly FileSnapshot _snapshot = new();
    private readonly List<WatchedPath> _paths = [];
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _again = new(StringComparer.Ordinal);
    private readonly SettlingPaths _settling;
    private readonly WatchSettings _settings;
    private readonly ModuleContext _context;
    private readonly Func<FileEvent, Task<MessageOutcome>> _emit;
    private readonly WatchMemory? _memory;
    private DateTimeOffset? _nextPoll;
    private Task<bool>? _waiting;
    private bool _overLimit;
    private bool _memoryFull;

    /// <summary>Watches nothing yet.</summary>
    /// <param name="settings">How to watch.</param>
    /// <param name="context">The module's context.</param>
    /// <param name="emit">Emits an event, and says what came of it.</param>
    public FileWatch(WatchSettings settings, ModuleContext context, Func<FileEvent, Task<MessageOutcome>> emit)
    {
        _settings = settings;
        _context = context;
        _emit = emit;
        _settling = new SettlingPaths(settings.Settle, settings.MaxWait);
        if (settings.Remembers)
            _memory = new WatchMemory(context.State, settings.Limit, context.Time);
    }

    /// <summary>Called on another thread when there's something for the driver to take, for one that isn't waiting.</summary>
    public Action? Woken { get; init; }

    /// <summary>What it watches, in the order it was given.</summary>
    public IReadOnlyList<WatchedPath> Paths => _paths;

    /// <summary>Whether something has happened that <see cref="TurnAsync"/> hasn't taken yet.</summary>
    public bool HasEvents => _events.Reader.TryPeek(out _);

    /// <summary>When there's next something to do without being woken: a path to look at, or a poll. Null if never.</summary>
    public DateTimeOffset? NextDue => Earliest(_settling.NextDue(), _nextPoll);

    /// <summary>
    /// Starts watching a path, or if it's watched already, takes the message it's from now. Its files are looked for by
    /// <see cref="ListAsync"/>, once every path that comes with it has been added.
    /// </summary>
    /// <exception cref="PermissionDeniedException">The pipeline, or the message the path came from, may not read it.</exception>
    /// <exception cref="IOException">The folder isn't there, or the system can't watch it.</exception>
    public void Add(WatchedPath path)
    {
        Demand(path);

        // The system can't watch a folder that isn't there, and waiting for one would hide a mistyped path (Q477).
        if (!Directory.Exists(path.Pattern.Root))
            throw new DirectoryNotFoundException($"the folder {path.Pattern.Root} isn't there.");
        StartWatcher(path.Pattern);
        var index = IndexOf(path.Pattern.Pattern);
        if (index >= 0)
            _paths[index] = path;
        else
            _paths.Add(path);
        _nextPoll ??= _settings.Poll is { } every ? _context.Time.GetUtcNow() + every : null;
    }

    /// <summary>Stops watching a path, saying nothing of its files. False if it isn't watched.</summary>
    public bool Remove(string pattern)
    {
        var index = IndexOf(pattern);
        if (index < 0)
            return false;
        var root = _paths[index].Pattern.Root;
        _paths.RemoveAt(index);
        if (!_paths.Any(path => path.Pattern.Root == root) && _watchers.Remove(root, out var watcher))
            watcher.Dispose();
        foreach (var file in _snapshot.Paths.Where(file => WatchedBy(file) is null).ToList())
            _snapshot.Remove(file, out _);
        if (_paths.Count == 0)
            _nextPoll = null;
        return true;
    }

    /// <summary>Whether this path is watched, as it's written with <c>~</c> expanded.</summary>
    public bool Has(string pattern) => IndexOf(pattern) >= 0;

    /// <summary>
    /// Looks for the files there now that weren't watched before, reporting them as <c>existing</c> says. The system's
    /// watchers are started first, so nothing that happens meanwhile is missed.
    /// </summary>
    public async ValueTask ListAsync(CancellationToken cancellationToken)
    {
        foreach (var path in _paths.ToList())
        {
            foreach (var file in path.Pattern.FilesUnder(path.Pattern.Root))
            {
                if (_snapshot.TryGet(file, out _) || WatchedBy(file) is not { } by || FileState.Of(file) is not { } state || !Track(file, state))
                    continue;
                _memory?.Matched(file);
                if (KindAtStart(file, state) is not { } kind)
                    continue;
                await _context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                Report(by, file, kind, state);
            }
        }
        await ReportGoneAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a file done: it's remembered as it was given, or else as it is now. A file that isn't there is ignored.</summary>
    public void Done(string file, FileState? given)
    {
        if ((given ?? FileState.Of(file)) is { } state && _memory is { } memory && !memory.Done(file, state))
            SayMemoryFull(file);
    }

    /// <summary>Forgets a file, saying nothing of it, as one marked done that has gone.</summary>
    public void Forget(string file) => _memory?.Forget(file);

    /// <summary>Marks a file not done: it's forgotten, and reported at the next <see cref="TurnAsync"/> if it's there and watched.</summary>
    public void NotDone(string file)
    {
        _memory?.Forget(file);
        _snapshot.Remove(file, out _);
        if (WatchedBy(file) is not null)
            _again.Add(file);
    }

    /// <summary>Waits until there's something for <see cref="TurnAsync"/> to do. False once it's disposed.</summary>
    public async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        _waiting ??= _events.Reader.WaitToReadAsync(cancellationToken).AsTask();
        if (NextDue is not { } wake)
        {
            await _waiting.ConfigureAwait(false);
        }
        else if (wake - _context.Time.GetUtcNow() is var delay && delay > TimeSpan.Zero)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(_waiting, LongTimer.DelayAsync(delay, _context.Time, timeout.Token)).ConfigureAwait(false);
            await timeout.CancelAsync().ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!_waiting.IsCompleted)
            return true;
        var more = await _waiting.ConfigureAwait(false);
        _waiting = null;
        return more;
    }

    /// <summary>Takes what has happened, and reports what came of each file that has settled.</summary>
    public async ValueTask TurnAsync(CancellationToken cancellationToken)
    {
        foreach (var file in _again.Order(StringComparer.Ordinal).ToList())
        {
            _again.Remove(file);
            if (FileState.Of(file) is not { } state || WatchedBy(file) is not { } by || !Track(file, state))
                continue;
            await _context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
            Report(by, file, FileEventKind.Found, state);
        }

        var now = _context.Time.GetUtcNow();
        while (_events.Reader.TryRead(out var path))
        {
            if (path is null)
                MarkEverything(now);
            else
                MarkPath(path, now);
        }
        if (_nextPoll is { } due && due <= now)
        {
            MarkEverything(now);
            _nextPoll = now + _settings.Poll!.Value;
        }
        foreach (var path in _settling.TakeDue(now))
            Look(path);
    }

    /// <summary>Stops watching everything.</summary>
    public void Dispose()
    {
        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        _events.Writer.TryComplete();
    }

    private int IndexOf(string pattern) => _paths.FindIndex(path => string.Equals(path.Pattern.Pattern, pattern, StringComparison.Ordinal));

    // Paths that start from one folder share a watcher, as the system allows a program only so many.
    private void StartWatcher(WatchPattern pattern)
    {
        if (_watchers.TryGetValue(pattern.Root, out var shared))
        {
            shared.IncludeSubdirectories |= pattern.Recursive;
            return;
        }
        var watcher = new FileSystemWatcher(pattern.Root)
        {
            IncludeSubdirectories = pattern.Recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => Happened(e.FullPath);
        watcher.Changed += (_, e) => Happened(e.FullPath);
        watcher.Deleted += (_, e) => Happened(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            Happened(e.OldFullPath);
            Happened(e.FullPath);
        };
        watcher.Error += (_, _) => Happened(null);
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
        _watchers[pattern.Root] = watcher;
    }

    private void Happened(string? path)
    {
        if (_events.Writer.TryWrite(path))
            Woken?.Invoke();
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    // A path an event named: a file to look at, or a folder whose files are, as when a folder is moved in or away.
    private void MarkPath(string path, DateTimeOffset now)
    {
        if (Directory.Exists(path))
        {
            var entered = false;
            foreach (var watched in _paths.Where(watched => watched.Pattern.Enters(path)))
            {
                entered = true;
                foreach (var file in watched.Pattern.FilesUnder(path))
                    _settling.Mark(file, now);
            }
            if (!entered)
                return;
        }
        else if (_snapshot.TryGet(path, out _) || _paths.Any(watched => watched.Pattern.Matches(path)))
        {
            _settling.Mark(path, now);
            return;
        }
        // A folder, or something not watched, which may be a folder that's gone: any files known under it are looked at.
        foreach (var known in _snapshot.Under(path))
            _settling.Mark(known, now);
    }

    // Events were lost, or it's time to poll: every file there, and every file known, is looked at again.
    private void MarkEverything(DateTimeOffset now)
    {
        foreach (var file in _paths.SelectMany(path => path.Pattern.FilesUnder(path.Pattern.Root)))
            _settling.Mark(file, now);
        foreach (var known in _snapshot.Paths.ToList())
            _settling.Mark(known, now);
    }

    // Compares a settled path with what was seen before, and says what happened to it, if anything did.
    private void Look(string path)
    {
        var state = FileState.Of(path);
        var known = _snapshot.TryGet(path, out var before);
        if (state is null)
        {
            if (!known)
                return;
            _snapshot.Remove(path, out _);
            if (WatchedBy(path) is { } last)
                Report(last, path, FileEventKind.Deleted, before);
            return;
        }
        if (WatchedBy(path) is not { } by)
        {
            // It's there but no longer one to watch, such as a permission taken away: forgotten without a word (Q475).
            _snapshot.Remove(path, out _);
            return;
        }
        if (!known)
        {
            if (Track(path, state.Value))
                Report(by, path, FileEventKind.Created, state.Value);
        }
        else if (before != state.Value)
        {
            _snapshot.Set(path, state.Value);
            Report(by, path, FileEventKind.Changed, state.Value);
        }
    }

    // What to report a file as when its path is first looked through, or null to say nothing.
    private FileEventKind? KindAtStart(string file, FileState state) => _settings.Existing switch
    {
        ExistingFiles.True => FileEventKind.Found,
        ExistingFiles.Changed when !_memory!.TryGet(file, out var remembered) => FileEventKind.Found,
        ExistingFiles.Changed when _memory.TryGet(file, out var remembered) && remembered != state => FileEventKind.Changed,
        _ => null,
    };

    // Reports the files remembered that have gone since (Q697). One whose folder can't be seen, as when a disk isn't
    // there, may not have, and one that's there but isn't watched, as past the limit, hasn't.
    private async ValueTask ReportGoneAsync(CancellationToken cancellationToken)
    {
        if (_memory is null)
            return;
        foreach (var file in _memory.Sort(file => _paths.Any(path => path.Pattern.Matches(file))))
        {
            if (_snapshot.TryGet(file, out _) || File.Exists(file) || !_memory.TryGet(file, out var last)
                || WatchedBy(file) is not { } by || !Directory.Exists(by.Pattern.Root))
            {
                continue;
            }
            await _context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
            Report(by, file, FileEventKind.Deleted, last);
        }
    }

    private void Report(WatchedPath by, string file, FileEventKind kind, FileState state)
    {
        var happened = new FileEvent(file, kind, state.Size, state.Modified)
        {
            Relative = by.Pattern.Relative(file) ?? Path.GetFileName(file),
            Sensitivity = _context.SensitivityOf(file), // its name alone may say too much
        };
        if (by.From is { } from)
            happened = happened with { Parents = [from] };
        var outcome = _emit(happened);
        if (_memory is null)
            return;
        if (kind == FileEventKind.Deleted)
            _memory.ReportedGone(file, outcome);
        else if (!_memory.Reported(file, state, outcome))
            SayMemoryFull(file);
        else
            _memoryFull = false;
    }

    private void SayMemoryFull(string file)
    {
        if (!_memoryFull)
            EmitError(file, $"Watch has no room to remember {file}, or any other new file, so they'll be reported again when it next starts. Set limit= to remember more, or state-memory under defaults.");
        _memoryFull = true;
    }

    // Adds a file to those watched, unless that would pass the limit, which is said once (Q476).
    private bool Track(string path, FileState state)
    {
        if (_snapshot.Count >= _settings.Limit)
        {
            if (!_overLimit)
                EmitError(path, $"Watch is already watching {_settings.Limit:N0} files, its limit, so it isn't watching {path}, or any others it finds, until some are deleted. Set limit= to watch more.");
            _overLimit = true;
            return false;
        }
        _overLimit = false;
        _snapshot.Set(path, state);
        return true;
    }

    // Emits an error that names a file, which is as sensitive as the file is marked.
    private void EmitError(string file, string error) => _context.Emit(new ErrorMessage { Error = error, Sensitivity = _context.SensitivityOf(file) });

    // Refuses a path the pipeline, or the message it came from, may not read: the folder watched, or for a path to one
    // file, that file.
    private void Demand(WatchedPath path) =>
        _context.DemandFile(MeepPermissions.FilesRead, path.From, path.Pattern.Demanded, carryMark: false);

    // The first path watched that a file comes under and may be read through. Each file must be one the pipeline, or
    // the message the path came from, may read, judged by its real path, so a link can't lead it elsewhere (Q475).
    private WatchedPath? WatchedBy(string file) =>
        _paths.FirstOrDefault(path => path.Pattern.Matches(file) && MayRead(path, file));

    private bool MayRead(WatchedPath path, string file)
    {
        try
        {
            _context.DemandFile(MeepPermissions.FilesRead, path.From, file, carryMark: false);
            return true;
        }
        catch (PermissionDeniedException)
        {
            return false;
        }
    }
}

/// <summary>A path <see cref="FileWatch"/> watches.</summary>
/// <param name="Written">The path as it was written.</param>
/// <param name="Pattern">The files it names.</param>
/// <param name="From">
/// The message that named it, whose credentials must allow each file, and which its events descend from (Q793); or null
/// for one the pipeline names.
/// </param>
internal sealed record WatchedPath(string Written, WatchPattern Pattern, Message? From);

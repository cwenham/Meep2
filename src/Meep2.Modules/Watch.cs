using System.Threading.Channels;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Watches files and emits a <see cref="FileEvent"/> when one is created, changed or deleted, and with
/// <c>existing=true</c>, one for each file there when it starts. In Meeplang:
/// <c>Watch "~/.claude/projects/**/*.jsonl" existing=true</c>. The path is written as a permission's file scope is, so
/// <c>**</c> stands for any number of folders; a folder without wildcards means every file under it. See watch.md.
/// </summary>
/// <remarks>
/// It listens for the system's file events, and looks at a file once it has been quiet for <c>settle</c>, comparing its
/// size and time of last change with what it saw before, so repeated or spurious events don't become messages. When
/// the system says events were lost, and every <c>poll</c> if set, it looks at every file again.
/// </remarks>
[Verb("Watch")]
[ChecksPermission(MeepPermissions.FilesRead, "the folder it watches, and each file it reports")]
[Emits(typeof(FileEvent))]
public sealed class Watch(WatchParameters parameters) : ASource
{
    // What the system's watcher tells the loop: a path something happened to, or null when events were lost.
    private readonly Channel<string?> _events = Channel.CreateUnbounded<string?>(new UnboundedChannelOptions { SingleReader = true });
    private readonly FileSnapshot _snapshot = new();
    private bool _overLimit;

    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        WatchPattern pattern;
        try
        {
            pattern = WatchPattern.Parse(parameters.Path, parameters.Hidden);
        }
        catch (FormatException exception)
        {
            context.EmitError($"Watch can't watch {parameters.Path}: {exception.Message}", exception);
            return;
        }
        context.DemandFile(MeepPermissions.FilesRead, null, pattern.Root);

        // The system can't watch a folder that isn't there, and waiting for one would hide a mistyped path (Q477).
        if (!Directory.Exists(pattern.Root))
        {
            context.EmitError($"Watch can't watch {parameters.Path}: the folder {pattern.Root} isn't there.");
            return;
        }
        using var watcher = Start(pattern);

        // The watcher starts first, so nothing that happens while the folder is listed is missed.
        foreach (var path in pattern.FilesUnder(pattern.Root))
        {
            if (!Allowed(path, context) || FileState.Of(path) is not { } state || !Track(path, state, context))
                continue;
            if (parameters.Existing)
                context.Emit(Event(pattern, path, FileEvents.Found, state));
        }

        await Follow(pattern, context, cancellationToken).ConfigureAwait(false);
    }

    private FileSystemWatcher Start(WatchPattern pattern)
    {
        var watcher = new FileSystemWatcher(pattern.Root)
        {
            IncludeSubdirectories = pattern.Recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => _events.Writer.TryWrite(e.FullPath);
        watcher.Changed += (_, e) => _events.Writer.TryWrite(e.FullPath);
        watcher.Deleted += (_, e) => _events.Writer.TryWrite(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            _events.Writer.TryWrite(e.OldFullPath);
            _events.Writer.TryWrite(e.FullPath);
        };
        watcher.Error += (_, _) => _events.Writer.TryWrite(null);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    // Takes events as they come, and looks at each path once it has settled, until the pipeline stops.
    private async Task Follow(WatchPattern pattern, ModuleContext context, CancellationToken cancellationToken)
    {
        var settling = new SettlingPaths(parameters.Settle, parameters.MaxWait);
        var nextPoll = parameters.Poll is { } every ? context.Time.GetUtcNow() + every : (DateTimeOffset?)null;
        Task<bool>? waiting = null;
        while (true)
        {
            var now = context.Time.GetUtcNow();
            var wake = Earliest(settling.NextDue(), nextPoll);
            waiting ??= _events.Reader.WaitToReadAsync(cancellationToken).AsTask();
            if (wake is null)
            {
                await waiting.ConfigureAwait(false);
            }
            else if (wake > now)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(wake.Value - now, context.Time, timeout.Token);
                await Task.WhenAny(waiting, delay).ConfigureAwait(false);
                await timeout.CancelAsync().ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (waiting.IsCompleted)
            {
                if (!await waiting.ConfigureAwait(false))
                    return;
                waiting = null;
            }

            now = context.Time.GetUtcNow();
            while (_events.Reader.TryRead(out var path))
            {
                if (path is null)
                    MarkEverything(pattern, settling, now);
                else
                    MarkPath(pattern, settling, path, now);
            }
            if (nextPoll is { } due && due <= now)
            {
                MarkEverything(pattern, settling, now);
                nextPoll = now + parameters.Poll!.Value;
            }
            foreach (var path in settling.TakeDue(now))
                Look(pattern, path, context);
        }
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    // A path an event named: a file to look at, or a folder whose files are, as when a folder is moved in or away.
    private void MarkPath(WatchPattern pattern, SettlingPaths settling, string path, DateTimeOffset now)
    {
        if (Directory.Exists(path))
        {
            if (!pattern.Enters(path))
                return;
            foreach (var file in pattern.FilesUnder(path))
                settling.Mark(file, now);
            foreach (var known in _snapshot.Under(path))
                settling.Mark(known, now);
            return;
        }
        if (pattern.Matches(path) || _snapshot.TryGet(path, out _))
        {
            settling.Mark(path, now);
            return;
        }
        // Something not watched, or a folder that's gone: any files known under it are gone too.
        foreach (var known in _snapshot.Under(path))
            settling.Mark(known, now);
    }

    // Events were lost, or it's time to poll: every file there, and every file known, is looked at again.
    private void MarkEverything(WatchPattern pattern, SettlingPaths settling, DateTimeOffset now)
    {
        foreach (var file in pattern.FilesUnder(pattern.Root))
            settling.Mark(file, now);
        foreach (var known in _snapshot.Paths.ToList())
            settling.Mark(known, now);
    }

    // Compares a settled path with what was seen before, and says what happened to it, if anything did.
    private void Look(WatchPattern pattern, string path, ModuleContext context)
    {
        var state = FileState.Of(path);
        var known = _snapshot.TryGet(path, out var before);
        if (state is null)
        {
            if (known && _snapshot.Remove(path, out before))
                context.Emit(Event(pattern, path, FileEvents.Deleted, before));
            return;
        }
        if (!pattern.Matches(path) || !Allowed(path, context))
        {
            // It's there but no longer one to watch, such as a permission taken away: forgotten without a word (Q475).
            _snapshot.Remove(path, out _);
            return;
        }
        if (!known)
        {
            if (Track(path, state.Value, context))
                context.Emit(Event(pattern, path, FileEvents.Created, state.Value));
        }
        else if (before != state.Value)
        {
            _snapshot.Set(path, state.Value);
            context.Emit(Event(pattern, path, FileEvents.Changed, state.Value));
        }
    }

    // Adds a file to those watched, unless that would pass the limit, which is said once (Q476).
    private bool Track(string path, FileState state, ModuleContext context)
    {
        if (_snapshot.Count >= parameters.Limit)
        {
            if (!_overLimit)
                context.EmitError($"Watch is already watching {parameters.Limit:N0} files, its limit, so it isn't watching {path}, or any others it finds, until some are deleted. Set limit= to watch more.");
            _overLimit = true;
            return false;
        }
        _overLimit = false;
        _snapshot.Set(path, state);
        return true;
    }

    // Each file must be one the pipeline may read, judged by its real path, so a link can't lead it elsewhere (Q475).
    private static bool Allowed(string path, ModuleContext context)
    {
        try
        {
            context.DemandFile(MeepPermissions.FilesRead, null, path);
            return true;
        }
        catch (PermissionDeniedException)
        {
            return false;
        }
    }

    private static FileEvent Event(WatchPattern pattern, string path, string kind, FileState state) =>
        new(path, kind, state.Size, state.Modified) { Relative = pattern.Relative(path) ?? Path.GetFileName(path) };
}

/// <summary>Parameters for <see cref="Watch"/>.</summary>
public sealed record WatchParameters
{
    /// <summary>The files to watch: a file, a folder (every file under it), or a pattern such as <c>~/notes/**/*.md</c>.</summary>
    [Positional]
    [FilePath]
    public required string Path { get; init; }

    /// <summary>Whether to emit a <c>Found</c> event for each file there when it starts. False unless set (Q471).</summary>
    public bool Existing { get; init; }

    /// <summary>How long a file must be quiet before it's looked at, so a burst of writes is one event. 1 s unless set (Q472).</summary>
    public TimeSpan Settle
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Settle), "settle= can't be less than zero.");
    } = TimeSpan.FromSeconds(1);

    /// <summary>The longest a file that never goes quiet waits before it's looked at anyway. 30 s unless set (Q472).</summary>
    public TimeSpan MaxWait
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(MaxWait), "max-wait= must be longer than zero.");
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often to look at every file as well, for file systems that don't send events, such as some network shares.
    /// Without it, Watch looks at every file only when the system says events were lost.
    /// </summary>
    public TimeSpan? Poll
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Poll), "poll= must be longer than zero.");
    }

    /// <summary>Whether files and folders whose names start with <c>.</c> are watched. False unless set (Q474).</summary>
    public bool Hidden { get; init; }

    /// <summary>How many files it watches at once. 100,000 unless set (Q476).</summary>
    public int Limit
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Limit), "limit= must be at least 1.");
    } = 100_000;
}

using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Runtime.Internal;
using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Runtime.State;

/// <summary>
/// A running pipeline's state store (state-store.md): its folder, what was saved when it opened, and the flush that
/// writes what changed, every <see cref="StateSettings.Flush"/>, on each module's own turn.
/// </summary>
internal sealed class PipelineStore : IAsyncDisposable
{
    private readonly Pipeline _pipeline;
    private readonly StateSettings _settings;
    private readonly StateFolder _folder;
    private readonly SemaphoreSlim _cycle = new(1, 1);
    private readonly TaskCompletionSource _clockReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _closing = new();
    private ITimer? _timer;
    private bool _needSnapshot;
    private bool _failing;

    private PipelineStore(Pipeline pipeline, StateSettings settings, StateFolder folder, BuildOptions build)
    {
        BuildOptions = build;
        _pipeline = pipeline;
        _settings = settings;
        _folder = folder;
        FlushEvery = settings.FlushFor(folder.Path);
        foreach (var notice in folder.Saved.Notices)
            pipeline.Notify($"State: {notice}.");

        // A log with frames in it is folded into a snapshot at the first flush.
        _needSnapshot = folder.Saved.FramesApplied > 0;

        // Usually the clock is good already, so modules starting find it ready.
        if (settings.ClockSynchronised())
            _clockReady.TrySetResult();
    }

    /// <summary>Completes once restored times can be believed (Q419).</summary>
    public Task ClockReady => _clockReady.Task;

    /// <summary>How saved messages are made again.</summary>
    public BuildOptions BuildOptions { get; }

    /// <summary>The pipeline's clock.</summary>
    public TimeProvider Clock => _pipeline.Options.Time;

    /// <summary>How often it writes what changed: <c>state-flush</c>, or the default for what the folder is on.</summary>
    public TimeSpan FlushEvery { get; }

    /// <summary>The settings it was opened with.</summary>
    public StateSettings Settings => _settings;

    /// <summary>
    /// Opens a pipeline's store: takes its folder, reads what's saved, and maps it to the running text's modules.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Another process has the pipeline's state open.</exception>
    /// <exception cref="StateDamagedException">Its saved state is damaged, and <c>state-damaged = stop</c>.</exception>
    public static PipelineStore Open(Pipeline pipeline, StateSettings settings)
    {
        var options = new StateFolderOptions
        {
            Sync = settings.Sync,
            Clock = pipeline.Options.Time,
            Build = new BuildOptions { Clock = pipeline.Options.Time, Root = pipeline.Credential, Vouched = true },
            About = About(pipeline, settings),
            Damaged = settings.Damaged,
        };
        var folder = StateFolder.Open(settings.FolderFor(pipeline.Name), options);
        try
        {
            var saved = folder.Saved;
            if (saved.Header is { } header && saved.Containers.Count > 0 && !string.Equals(header.Text, pipeline.Options.Text, StringComparison.Ordinal))
            {
                if (settings.Match is { } match)
                    saved.Renumber(match(header));
                else
                    saved.Renumber(new Dictionary<int, int>());
            }
            return new PipelineStore(pipeline, settings, folder, options.Build);
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    // What a snapshot says of the pipeline, so the next text's modules can be matched to it.
    private static StateHeader About(Pipeline pipeline, StateSettings settings) =>
        new() { Pipeline = pipeline.Name, Text = pipeline.Options.Text, Includes = pipeline.Options.State?.Includes ?? settings.Includes };

    /// <summary>Starts the flush, and the wait for a synchronised clock.</summary>
    public void Start()
    {
        _ = WaitForClockAsync();
        var timer = _pipeline.Options.Time.CreateTimer(_ => FlushInBackground(), null, FlushEvery, FlushEvery);
        Interlocked.Exchange(ref _timer, timer)?.Dispose();
    }

    // Flushes off the timer's own thread: a flush syncs the disk, which can take seconds on a busy one, and every
    // timer that thread fires would wait behind it, Interval's included. A flush due while one is still going is
    // skipped, as the next takes up whatever changed meanwhile.
    private void FlushInBackground()
    {
        if (Interlocked.Exchange(ref _flushing, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _pipeline.FlushStateAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _flushing, 0);
            }
        });
    }

    private int _flushing;

    /// <summary>A live change: the next flush writes a snapshot, since numbers may have changed (state-store.md).</summary>
    public void Changed() => _needSnapshot = true;

    /// <summary>Takes a container's saved state, if there is any. Each is taken once.</summary>
    public SavedContainer? Take(ContainerId id)
    {
        // Modules start at once, each taking its own.
        lock (_unclaimed)
            return _folder.Saved.Containers.Remove(id, out var saved) ? saved : null;
    }

    // Guards what's saved and not yet taken by a module.
    private readonly Lock _unclaimed = new();

    /// <summary>How messages held in state are written: as Q415 says, with secrets left out.</summary>
    public WriteOptions WriteOptions => new()
    {
        Family = FamilyRule.Named,
        FamNames = _pipeline.Options.FamNames,
        Clock = _pipeline.Options.Time,
    };

    /// <summary>
    /// Writes what changed since the last flush as a frame, or everything as a snapshot when one is due. Each module
    /// hands over its changes on its own turn, unless <paramref name="final"/>, when the modules have stopped.
    /// </summary>
    public async Task CycleAsync(IReadOnlyList<Node> nodes, bool final)
    {
        await _cycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing.IsCancellationRequested)
                return;
            var snapshot = final || _needSnapshot || (_folder.LogBytes > Math.Max(_folder.SnapshotBytes, _settings.SnapshotBytes));
            var chunks = new List<byte[]>();
            var now = _pipeline.Options.Time.GetUtcNow().UtcDateTime;
            var write = WriteOptions;
            foreach (var node in nodes)
            {
                var states = node.SavedStates();
                if (states.Count == 0 || (!snapshot && !states.Any(s => s.HasChanges)))
                    continue;
                void Collect()
                {
                    foreach (var state in states)
                        chunks.AddRange(state.Collect(snapshot, now, write));
                }
                if (!final && node is InflectionNode inflection)
                {
                    await inflection.OnTurnAsync(() =>
                    {
                        Collect();
                        return ValueTask.CompletedTask;
                    }).ConfigureAwait(false);
                }
                else
                {
                    Collect();
                }
            }
            if (snapshot)
            {
                // What's saved and not yet taken is carried over, since a module may open it later, as a source does
                // once it starts. At the end, a module that opened other state but not this has no use for it.
                lock (_unclaimed)
                {
                    foreach (var (id, saved) in _folder.Saved.Containers.ToList())
                    {
                        if (final && nodes.Any(n => n.Info.Number == id.Number && n.Touched(id.Inflection)))
                        {
                            _folder.Saved.Containers.Remove(id);
                            _pipeline.Notify($"State: {id}'s saved state was dropped, as its module didn't open it.");
                        }
                        else
                        {
                            chunks.Add(StateChunks.Rewrite(id, saved));
                        }
                    }
                }
                _folder.Snapshot(About(_pipeline, _settings), chunks);
                _needSnapshot = false;
            }
            else if (chunks.Count > 0 || _folder.Pending > 0)
            {
                _folder.Append(chunks);
            }
            if (_failing)
            {
                _failing = false;
                _pipeline.Notify("State: is being written again.");
            }
        }
        catch (IOException exception)
        {
            // A full disk, say: a frame is kept to write next time; a snapshot is tried again whole.
            if (final || !_failing)
                _pipeline.Notify($"State: couldn't be written ({exception.Message}). It's kept in memory and tried again at the next flush.");
            _failing = true;
            if (exception is not StateFolderLockedException)
                _needSnapshot |= _folder.Pending == 0;
        }
        finally
        {
            _cycle.Release();
        }
    }

    /// <summary>Stops the flush. The pipeline writes a last snapshot first, at a clean stop.</summary>
    public async ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        await _cycle.WaitAsync().ConfigureAwait(false);
        _closing.Cancel();
        _folder.Dispose();
        _cycle.Release();
        _closing.Dispose();
    }

    /// <summary>Stops the timer, so no flush starts after the modules have stopped.</summary>
    public void StopFlushing() => _timer?.Dispose();

    // Waits, on the real clock, for the computer's to be synchronised, or for ClockWait (Q419).
    private async Task WaitForClockAsync()
    {
        if (_clockReady.Task.IsCompleted)
            return;
        var waited = TimeSpan.Zero;
        var step = TimeSpan.FromSeconds(1);
        try
        {
            while (!_settings.ClockSynchronised())
            {
                if (waited >= _settings.ClockWait)
                {
                    _pipeline.Notify($"State: the computer's clock still isn't synchronised after {Meep2.Shared.DurationText.Write(_settings.ClockWait)}, so restored timers go ahead on it as it is.");
                    break;
                }
                if (waited == TimeSpan.Zero)
                    _pipeline.Notify("State: the computer's clock isn't synchronised yet, so restored timers wait for it.");
                await Task.Delay(step, _closing.Token).ConfigureAwait(false);
                waited += step;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        _clockReady.TrySetResult();
        await _pipeline.FlushRestoredAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// A module's state when its pipeline's state is saved: containers are filled from what was saved as they're opened,
/// and handed over to the store at each flush.
/// </summary>
internal sealed class SavedModuleState(PipelineStore store, Node node, string? inflection, TimeProvider time) : ModuleState(time)
{
    /// <summary>Whether any container was filled from saved state.</summary>
    public bool Restored { get; private set; }

    public override bool IsSaved => true;

    public override Task ClockReady => store.ClockReady;

    public override long Limit => store.Settings.ModuleLimit;

    /// <summary>Its containers' changes, or all of them, as chunks for a frame or a snapshot.</summary>
    public IEnumerable<byte[]> Collect(bool all, DateTime now, WriteOptions options)
    {
        Writing?.Invoke();
        Written();
        var chunks = new List<byte[]>();
        foreach (var container in Containers)
        {
            if (StateChunks.Write(Id(container.Name), container, all, now, options) is { } chunk)
                chunks.Add(chunk);
        }
        return chunks;
    }

    internal override void Opened(StateContainer container, StateContainer? before)
    {
        var id = Id(container.Name);
        if (before is not null)
        {
            // Another type under the same name, as after a plugin was reloaded: carried over through what it writes.
            try
            {
                var chunk = StateChunks.Write(id, before, all: true, store.Clock.GetUtcNow().UtcDateTime, store.WriteOptions)!;
                SavedContainer.Read(chunk, store.BuildOptions).RestoreInto(container);
            }
            catch (Exception exception) when (exception is RecordingFormatException or NotSupportedException)
            {
                Notice($"forgot its {container.Name}, which can't be read as {container.ValueType.Name}: {exception.Message}");
                container.RemoveAll();
            }
            return;
        }
        if (store.Take(id) is not { } saved)
            return;
        if (!string.Equals(saved.Shape, container.Shape, StringComparison.Ordinal))
        {
            Notice($"dropped its saved {container.Name}, which was for {saved.Shape ?? "no shape"}, as it's now for {container.Shape ?? "no shape"}");
            container.Version = saved.Version;
            return;
        }
        try
        {
            saved.RestoreInto(container);
            Restored = true;
        }
        catch (RecordingFormatException exception)
        {
            Notice($"dropped its saved {container.Name}: {exception.Message}");
            container.RemoveAll();
            container.Version = saved.Version;
        }
    }

    internal override void Notice(string text) => node.Pipeline.Notify($"{node.Info} {text}.");

    // The container's identity now: the module's number may have changed with a live change.
    private ContainerId Id(string name) => new(node.Info.Number, node.Info.Verb, inflection, name);
}

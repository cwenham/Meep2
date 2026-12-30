using Meep2.Runtime.Verifying;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Runtime.Internal;
using Meep2.SDK.Messages;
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

    // Whether the text changed since the last snapshot, so the files number modules another way than the pipeline does.
    private volatile bool _renumbered;
    private bool _failing;

    private PipelineStore(Pipeline pipeline, StateSettings settings, StateFolder folder, BuildOptions build, bool renumbered)
    {
        _renumbered = renumbered;
        BuildOptions = build;
        _pipeline = pipeline;
        _settings = settings;
        _folder = folder;
        _copies = new StateCopies(pipeline);
        FlushEvery = settings.FlushFor(folder.Path);
        foreach (var notice in folder.Saved.Notices)
            pipeline.Notify($"State: {notice}.");

        // A log with frames in it is folded into a snapshot at the first flush, and state from another text is written
        // under this one, before any frame that numbers modules by it.
        _needSnapshot = renumbered || folder.Saved.FramesApplied > 0;

        // Usually the clock is good already, so modules starting find it ready.
        if (settings.ClockSynchronised())
            _clockReady.TrySetResult();
    }

    /// <summary>Completes once restored times can be believed (Q419).</summary>
    public Task ClockReady => _clockReady.Task;

    /// <summary>Until when modules hold reports that something didn't come, after a standby takeover (<c>standby-grace</c>, Q576).</summary>
    public DateTime? QuietUntil { get; internal set; }

    /// <summary>How saved messages are made again.</summary>
    public BuildOptions BuildOptions { get; }

    /// <summary>The pipeline's clock.</summary>
    public TimeProvider Clock => _pipeline.Options.Time;

    /// <summary>How often it writes what changed: <c>state-flush</c>, or the default for what the folder is on.</summary>
    public TimeSpan FlushEvery { get; }

    /// <summary>The settings it was opened with.</summary>
    public StateSettings Settings => _settings;

    /// <summary>How long tombstones are kept in a merged pipeline's latest values (<c>merge-tombstones</c>, Q596).</summary>
    public TimeSpan Tombstones => _pipeline.Options.MergeTombstones;

    /// <summary>Says something in the pipeline's notices.</summary>
    public void Notify(string text) => _pipeline.Notify(text);

    private readonly HashSet<ContainerId> _told = [];

    /// <summary>Whether a container is mentioned for the first time, so a notice about it is given once.</summary>
    public bool FirstTime(ContainerId id)
    {
        lock (_told)
            return _told.Add(id);
    }

    /// <summary>The epoch it writes frames in.</summary>
    public long Epoch => _folder.Epoch;

    /// <summary>The pipeline's place in its group, when it merges (merging.md); null otherwise.</summary>
    public MergeMembership? Merge { get; set; }

    /// <summary>The pipeline's own name, for the state its modules share.</summary>
    public string PipelineName => _pipeline.Name;

    private SavedModuleState? _shared;

    /// <summary>State the pipeline's modules share, such as a merged pipeline's Bayes trees (Q597), made as it's first asked for.</summary>
    public SavedModuleState SharedState
    {
        get
        {
            lock (_unclaimed)
                return _shared ??= new SavedModuleState(this, null, null, _pipeline.Options.Time);
        }
    }

    /// <summary>The shared state, if it has been made.</summary>
    internal SavedModuleState? SharedIfMade
    {
        get
        {
            lock (_unclaimed)
                return _shared;
        }
    }

    private (PipelineOptions Options, string Hash)? _textHash;

    /// <summary>The hash of the text the pipeline runs now, with the files it includes, which says how its modules are numbered.</summary>
    public string TextHash
    {
        get
        {
            var options = _pipeline.Options;
            lock (_unclaimed)
            {
                if (_textHash is not { } known || !ReferenceEquals(known.Options, options))
                    _textHash = known = (options, HashOf(options));
                return known.Hash;
            }
        }
    }

    /// <summary>The hash of the text a pipeline with <paramref name="options"/> runs.</summary>
    public string HashOf(PipelineOptions options) =>
        new StateHeader { Text = options.Text, Includes = (options.State ?? _settings).Includes }.TextHash;

    // Chunks from other members for containers not opened yet, merged into them when they are.
    private readonly Dictionary<ContainerId, List<(byte[] Chunk, bool Whole)>> _pendingMerges = [];

    /// <summary>Keeps a chunk from another member until its container is opened. At most 64 chunks a container are kept.</summary>
    public void Hold(ContainerId id, byte[] chunk, bool whole)
    {
        lock (_unclaimed)
        {
            if (!_pendingMerges.TryGetValue(id, out var held))
                _pendingMerges[id] = held = [];
            if (whole)
                held.RemoveAll(h => h.Whole);
            if (held.Count < 64)
                held.Add((chunk, whole));
        }
    }

    /// <summary>Takes the chunks held for a container as it's opened.</summary>
    public List<(byte[] Chunk, bool Whole)>? TakeHeld(ContainerId id)
    {
        lock (_unclaimed)
            return _pendingMerges.Remove(id, out var held) ? held : null;
    }

    /// <summary>
    /// Takes every chunk held for a module: a live change is about to give the modules other numbers, so they'd be merged
    /// into the wrong ones. The member they're from sends its whole state again once it runs the new text too.
    /// </summary>
    public IReadOnlyList<(ContainerId Id, byte[] Chunk, bool Whole)> TakeAllHeld()
    {
        lock (_unclaimed)
        {
            var taken = _pendingMerges.Where(p => p.Key.Number != SavedModuleState.SharedNumber).ToList();
            foreach (var (id, _) in taken)
                _pendingMerges.Remove(id);
            return [.. taken.SelectMany(p => p.Value.Select(h => (p.Key, h.Chunk, h.Whole)))];
        }
    }

    /// <summary>The sequence number of the last frame it wrote.</summary>
    public long Sequence => _folder.Sequence;

    private StateFeed? _feed;

    /// <summary>
    /// The frames it writes, for a standby's followers (standby.md), made the first time it's asked for. Once there is
    /// one, every snapshot is written after a frame of what changed, so a follower never misses a change folded into one.
    /// </summary>
    public StateFeed Feed
    {
        get
        {
            lock (_unclaimed)
                return _feed ??= new StateFeed(this, _pipeline.Name);
        }
    }

    // Which containers' changes may go to another daemon.
    private readonly StateCopies _copies;

    /// <summary>
    /// Joins a follower at the frame <paramref name="sequence"/> of <paramref name="epoch"/> (standby.md, Q571), with the
    /// flush held so nothing is written meanwhile: frames from the newest log if it's in it, or the newest snapshot and
    /// its log if not; then every frame written after.
    /// </summary>
    internal async Task<StateFeedReader> JoinAsync(StateFeed feed, long epoch, long sequence, CancellationToken cancellationToken)
    {
        await _cycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        while (_renumbered && !_closing.IsCancellationRequested)
        {
            // The files are still another text's: by its numbers, a module's @state=local couldn't be told.
            _cycle.Release();
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            await _cycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            if (_closing.IsCancellationRequested)
                throw new InvalidOperationException($"{_pipeline.Name} isn't running here now.");
            var newest = _folder.ReadNewest(_copies.Allow);
            if (_copies.Withdrawn is null)
                return newest.After(epoch, sequence) is { } after ? feed.Add(null, after) : feed.Add(newest, newest.Frames);
            // Some of a module's state was in it before the change that made it too sensitive: read without any of it, it
            // goes whole, since the follower may have some already.
            newest = _folder.ReadNewest(_copies.Allow);
            return feed.Add(newest, newest.Frames);
        }
        finally
        {
            _cycle.Release();
        }
    }

    /// <summary>
    /// Opens a pipeline's store: takes its folder, reads what's saved, and maps it to the running text's modules.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Another process has the pipeline's state open.</exception>
    /// <exception cref="StateDamagedException">Its saved state is damaged, and <c>state-damaged = stop</c>.</exception>
    /// <param name="pipeline">The pipeline.</param>
    /// <param name="settings">Where and how its state is saved.</param>
    /// <param name="epoch">The epoch to write frames in, as a standby leader's term (standby.md); or null for one more than the folder's last.</param>
    public static PipelineStore Open(Pipeline pipeline, StateSettings settings, long? epoch = null)
    {
        var options = new StateFolderOptions
        {
            Sync = settings.Sync,
            Clock = pipeline.Options.Time,
            Build = new BuildOptions
            {
                Clock = pipeline.Options.Time,
                Root = pipeline.Credential,
                Vouched = true,
                VerifyAgain = saved => SavedVerification.Again(saved, pipeline.Gates.Store, (pipeline.Options.VerifyTime ?? TimeProvider.System).GetUtcNow().UtcDateTime),
            },
            About = About(pipeline, settings),
            Damaged = settings.Damaged,
            Epoch = epoch,
            CompactAt = settings.SnapshotBytes,
        };
        var folder = StateFolder.Open(settings.FolderFor(pipeline.Name), options);
        try
        {
            var saved = folder.Saved;
            var renumbered = saved.Header is { } header && header.TextHash != options.About.TextHash;
            if (renumbered)
                saved.Renumber(settings.Match ?? (_ => StateMatches.None), settings.KeepRemoved, pipeline.Options.Time.GetUtcNow().UtcDateTime);
            return new PipelineStore(pipeline, settings, folder, options.Build, renumbered);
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
        if (_renumbered)
            FlushInBackground();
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

    /// <summary>A module's state is no longer saved: the next flush writes a snapshot, which leaves out what was.</summary>
    public void Dropped() => _needSnapshot = true;

    /// <summary>A live change: the next flush writes a snapshot, since numbers may have changed (state-store.md).</summary>
    public void Changed() => _needSnapshot = _renumbered = true;

    /// <summary>Takes a container's saved state for a module, or for the pipeline itself, if there is any. Each is taken once.</summary>
    public SavedContainer? Take(Node? node, ContainerId id)
    {
        // Modules start at once, each taking its own.
        lock (_unclaimed)
        {
            return node?.Unopened is { } unopened
                ? unopened.Remove((id.Inflection, id.Name), out var own) ? own : null
                : _folder.Saved.Containers.Remove(id, out var saved) ? saved : null;
        }
    }

    // Guards what's saved and not yet taken by a module.
    private readonly Lock _unclaimed = new();

    /// <summary>What's saved and not yet taken by a module, and what's set aside, under <see cref="Unclaimed"/>.</summary>
    internal SavedState Saved => _folder.Saved;

    /// <summary>Guards <see cref="Saved"/>.</summary>
    internal Lock Unclaimed => _unclaimed;

    // Forgets the state of modules that went longer ago than it's kept, which a snapshot then leaves out.
    private void ForgetOld()
    {
        IReadOnlyList<SetAside> gone;
        lock (_unclaimed)
            gone = _folder.Saved.Aside.Expire((_pipeline.Options.State ?? _settings).KeepRemoved, Clock.GetUtcNow().UtcDateTime);
        foreach (var group in gone)
        {
            _needSnapshot = true;
            _pipeline.Notify($"State: {SetAsideStates.Note(group)}.");
        }
    }

    /// <summary>How messages held in state are written: as Q415 says, with secrets left out.</summary>
    public WriteOptions WriteOptions => new()
    {
        Family = FamilyRule.Named,
        FamNames = _pipeline.Options.FamNames,
        MoreSensitiveAncestors = true,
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
            ForgetOld();
            var snapshot = final || _needSnapshot || (_folder.LogBytes > Math.Max(_folder.SnapshotBytes, _settings.SnapshotBytes));
            if (snapshot && _feed is not null && !_renumbered)
            {
                // A follower gets frames, not snapshots: what changed goes in a frame first, or it would only be in the
                // snapshot, and never reach the followers (standby.md).
                var changes = await CollectAsync(nodes, all: false, final).ConfigureAwait(false);
                if (changes.Count > 0 || _folder.Pending > 0)
                    Publish(_folder.Append(changes));
            }
            var chunks = await CollectAsync(nodes, snapshot, final).ConfigureAwait(false);
            if (snapshot)
                TakeSnapshot(nodes, chunks, final);
            else if (chunks.Count > 0 || _folder.Pending > 0)
                Publish(_folder.Append(chunks));

            // A module's state has become too sensitive to copy, and the followers have some of it: they start again from a
            // snapshot, which is sent without it.
            if (_copies.Withdrawn is not null && _feed is not null)
                TakeSnapshot(nodes, await CollectAsync(nodes, all: true, final).ConfigureAwait(false), final);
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

    // Writes a snapshot of everything: what the modules hold, in chunks, and what none of them has taken.
    private void TakeSnapshot(IReadOnlyList<Node> nodes, List<byte[]> chunks, bool final)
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
        StateHeader about;
        lock (_unclaimed)
        {
            chunks.AddRange(_folder.Saved.Aside.Chunks());
            about = About(_pipeline, _settings) with { Aside = _folder.Saved.Aside.Origins };
        }
        // Followers that have it by the old text's numbers, or have state they mustn't, start again from this snapshot.
        var why = _renumbered ? "the pipeline's text changed" : _copies.Withdrawn;
        _folder.Snapshot(about, chunks, why is not null);
        if (why is not null)
        {
            _renumbered = false;
            _copies.Restarted();
            _feed?.Restart(why);
        }
        _needSnapshot = false;
    }

    // Each module's changes, or everything, as chunks: on the module's own turn, unless it has stopped.
    private async Task<List<byte[]>> CollectAsync(IReadOnlyList<Node> nodes, bool all, bool final)
    {
        var chunks = new List<byte[]>();
        var now = _pipeline.Options.Time.GetUtcNow().UtcDateTime;
        var write = WriteOptions;
        if (SharedIfMade is { } shared && (all || shared.HasChanges))
            chunks.AddRange(shared.Collect(all, now, write));
        foreach (var node in nodes)
        {
            var states = node.SavedStates();
            if (states.Count == 0 || (!all && !states.Any(s => s.HasChanges)))
                continue;
            void Collect()
            {
                foreach (var state in states)
                    chunks.AddRange(state.Collect(all, now, write));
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
        return chunks;
    }

    // Hands frames just written to the followers, without the changes that mustn't leave the daemon.
    private void Publish(IReadOnlyList<byte[]> written)
    {
        if (_feed is not { } feed || written.Count == 0)
            return;
        feed.Publish([.. written.Select(frame => StateFrames.Keeping(frame, _copies.Allow))]);
    }

    /// <summary>Stops the flush. The pipeline writes a last snapshot first, at a clean stop.</summary>
    public async ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        _feed?.Close();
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
internal sealed class SavedModuleState(PipelineStore store, Node? node, string? inflection, TimeProvider time) : ModuleState(time)
{
    /// <summary>The inflection whose state it is, or null.</summary>
    public string? Inflection => inflection;

    /// <summary>The module number of the state a pipeline's modules share.</summary>
    public const int SharedNumber = 0;

    public override bool Merges => store.Merge is not null && node?.Spec.Options.State != StateKeeping.Local;

    public override string Replica => Merges ? store.Merge!.Replica : base.Replica;

    public override StateOwners Owners => Merges ? store.Merge!.Owners : base.Owners;

    public override HybridClock Clock => store.Merge?.Clock ?? base.Clock;

    public override TimeSpan TombstonesKept => store.Tombstones;

    public override ModuleState? Pipeline => node is null ? this : store.SharedState;

    /// <summary>Whether any container was filled from saved state.</summary>
    public bool Restored { get; private set; }

    public override bool IsSaved => true;

    public override Task ClockReady => store.ClockReady;

    public override long Limit => store.Settings.ModuleLimit;

    public override DateTime? QuietUntil => store.QuietUntil;

    /// <summary>Its containers' changes, or all of them, as chunks for a frame or a snapshot.</summary>
    /// <remarks>
    /// A module that has taken a grave message, or makes them, keeps its state only in memory, since nothing lets a grave
    /// message out, to the disk or to another daemon (sensitivity.md, Q854). What was saved before that goes with the next
    /// snapshot, so a restart finds none rather than some from long ago.
    /// </remarks>
    public IEnumerable<byte[]> Collect(bool all, DateTime now, WriteOptions options)
    {
        Writing?.Invoke();
        Written();
        var kept = node?.MayQuote == Sensitivity.Grave;
        if (kept && node!.FirstNotSaved())
        {
            store.Dropped();
            Notice("has a grave message in its state, so it's no longer saved: it's kept only in memory, and stopping the pipeline loses it");
        }
        var chunks = new List<byte[]>();
        foreach (var container in Containers)
        {
            // An entry may be worked out from anything the module has taken, so it's all as sensitive as that (Q951).
            // Nothing is left to be, once it's empty.
            if (all && container.Count == 0 && container.Tombstones == 0)
                container.Sensitivity = Sensitivity.Unmarked;
            else if (node is not null)
                container.Holds(node.MayQuote);

            // Written even if it isn't kept, so its changes don't pile up.
            if (StateChunks.Write(Id(container.Name), container, all, now, options) is { } chunk && !kept)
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
        if (store.Take(node, id) is { } saved)
        {
            if (!string.Equals(saved.Shape, container.Shape, StringComparison.Ordinal))
            {
                Notice($"dropped its saved {container.Name}, which was for {saved.Shape ?? "no shape"}, as it's now for {container.Shape ?? "no shape"}");
                container.Version = saved.Version;
            }
            else
            {
                try
                {
                    saved.RestoreInto(container);
                    Restored = true;
                    node?.Takes(saved.Sensitivity);
                }
                catch (RecordingFormatException exception)
                {
                    Notice($"dropped its saved {container.Name}: {exception.Message}");
                    container.RemoveAll();
                    container.Version = saved.Version;
                }
            }
        }

        // What other members sent before it was opened (merging.md).
        if (store.TakeHeld(id) is { } held && container.Merges)
        {
            foreach (var (chunk, whole) in held)
                MergeChunk(container, chunk, whole);
        }
        else if (Merges && !container.Merges && node is not null && node.Spec.Options.State == StateKeeping.Saved && store.FirstTime(id))
        {
            Notice($"keeps its {container.Name} on this daemon: it's a {container.Kind}, which doesn't merge with other daemons' (merging.md, Q588)");
        }
    }

    /// <summary>The container called <paramref name="name"/>, if it has been opened.</summary>
    public StateContainer? Find(string name) => Containers.FirstOrDefault(c => c.Name == name);

    /// <summary>Merges a chunk another member wrote into one of its containers. Returns how many entries it took.</summary>
    public int MergeChunk(StateContainer container, byte[] chunk, bool whole)
    {
        try
        {
            // What it was trusted with isn't checked again here, only for this pipeline's own state: whether the holder of
            // a credential proved its key is only that daemon's word.
            var saved = SavedContainer.Read(chunk, store.BuildOptions with { VerifyAgain = null });
            if (!string.Equals(saved.Shape, container.Shape, StringComparison.Ordinal))
                return 0; // another shape there: its parameters differ, which a different text would show (Q599)
            node?.Takes(saved.Sensitivity);
            return saved.MergeInto(container, whole);
        }
        catch (RecordingFormatException exception)
        {
            Notice($"couldn't merge another daemon's {container.Name}: {exception.Message}");
            return 0;
        }
    }

    internal override void Notice(string text) => store.Notify(node is null ? $"The pipeline's shared state {text}." : $"{node.Info} {text}.");

    // The container's identity now: the module's number may have changed with a live change.
    private ContainerId Id(string name) => node is null ? new(SharedNumber, "Pipeline", null, name) : new(node.Info.Number, node.Info.Verb, inflection, name);
}

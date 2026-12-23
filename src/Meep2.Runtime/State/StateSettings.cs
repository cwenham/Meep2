using Meep2.Codec.State;

namespace Meep2.Runtime;

/// <summary>
/// How a pipeline's state is saved (state-store.md): where, how often, and with what limits. A pipeline saves its state
/// only when its options have these (<see cref="PipelineOptions.State"/>): daemon pipelines do, and <c>meep run</c> with
/// <c>--state</c> (Q423).
/// </summary>
public sealed record StateSettings
{
    /// <summary>The pipeline's state folder, as <see cref="StateFolder.For"/> makes it. Without it, the one for the pipeline's name in <see cref="Home"/>.</summary>
    public string? Folder { get; init; }

    /// <summary>The Meep folder, <c>~/.meep</c>, whose <c>state</c> folder holds the pipeline's, by its name (Q507), when <see cref="Folder"/> isn't set.</summary>
    public string? Home { get; init; }

    /// <summary>The state folder for a pipeline with this name.</summary>
    public string FolderFor(string pipeline) =>
        Folder ?? StateFolder.For(Home ?? throw new InvalidOperationException("A pipeline's state settings need its folder or the Meep folder."), pipeline);

    /// <summary>
    /// How often changes are written (<c>state-flush</c> under <c>defaults</c>, Q422). Unless it's set, every second, or
    /// every 5 seconds on an SD card (<see cref="FlushFor"/>).
    /// </summary>
    public TimeSpan? Flush
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Flush), value, "state-flush must be longer than zero.");
    }

    /// <summary>How often changes are written when <c>state-flush</c> isn't set: every second.</summary>
    public static TimeSpan DefaultFlush { get; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often changes are written to an SD card when <c>state-flush</c> isn't set: every 5 seconds, a fifth of what
    /// the card would take at one a second, for up to 5 seconds more to redo after a power cut (state-store.md, "Wear").
    /// </summary>
    public static TimeSpan SdCardFlush { get; } = TimeSpan.FromSeconds(5);

    /// <summary>How often changes are written to <paramref name="folder"/>: <see cref="Flush"/> if it's set, or the default for what the folder is on.</summary>
    public TimeSpan FlushFor(string folder) =>
        Flush ?? (StateStorage.IsOnSdCard(folder) ? SdCardFlush : DefaultFlush);

    /// <summary>
    /// How long the log may grow before a snapshot replaces it, once it's longer than the snapshot too
    /// (<c>state-snapshot</c>, Q499): 1 MB unless set.
    /// </summary>
    public long SnapshotBytes
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(SnapshotBytes), value, "state-snapshot must be more than zero bytes.");
    } = 1024 * 1024;

    /// <summary>The most a module's state may take to write (<c>state-memory</c>, Q503): 64 MB unless set.</summary>
    public long ModuleLimit
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(ModuleLimit), value, "state-memory must be more than zero bytes.");
    } = 64L * 1024 * 1024;

    /// <summary>
    /// What opening the store does when its saved state is damaged (<c>state-damaged</c>, Q500): carries on with what
    /// could be read unless set to stop.
    /// </summary>
    public StateDamaged Damaged { get; init; } = StateDamaged.CarryOn;

    /// <summary>
    /// How long the state of a module taken out of the pipeline is kept, in case it's put back
    /// (<c>state-keep-removed</c>, Q796): 7 days unless set. No time at all forgets it at once.
    /// </summary>
    public TimeSpan KeepRemoved
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(KeepRemoved), value, "state-keep-removed can't be less than zero.");
    } = TimeSpan.FromDays(7);

    /// <summary>Whether each write is synced to the disk before it counts as done (Q422). Tests turn it off.</summary>
    public bool Sync { get; init; } = true;

    /// <summary>How long restored timers wait for the computer's clock to be synchronised before going ahead (Q419).</summary>
    public TimeSpan ClockWait { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Whether the computer's clock is synchronised now. <see cref="SystemClock.IsSynchronised"/> unless a test says otherwise.</summary>
    public Func<bool> ClockSynchronised { get; init; } = SystemClock.IsSynchronised;

    /// <summary>
    /// For a snapshot saved from another text of the pipeline, which module of the running text each of its modules is,
    /// by number (Q418). The loader sets it, matching with <c>ModuleMatcher</c>. Without it, state saved from another
    /// text matches nothing.
    /// </summary>
    public Func<StateHeader, StateMatches>? Match { get; init; }

    /// <summary>The text of each file the pipeline includes, by path, saved with each snapshot for matching later.</summary>
    public IReadOnlyDictionary<string, string> Includes { get; init; } = new Dictionary<string, string>();
}

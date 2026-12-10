namespace Meep2.SDK.State;

/// <summary>
/// A module's state (<c>context.State</c>, state-store.md): the containers it keeps what it remembers in, which the
/// store saves and restores when the pipeline's state is saved. Without a store, as in <c>meep run</c> without
/// <c>--state</c> or under <c>@state=none</c>, the same containers work in memory only.
/// </summary>
public class ModuleState
{
    private readonly Dictionary<string, StateContainer> _containers = new(StringComparer.Ordinal);
    private volatile bool _hasChanges;

    /// <summary>A module's state kept in memory only, on <paramref name="time"/>.</summary>
    internal ModuleState(TimeProvider time)
    {
        Time = time;
    }

    /// <summary>A module's state kept in memory only, as a module has when nothing saves it.</summary>
    public static ModuleState InMemory(TimeProvider? time = null) => new(time ?? TimeProvider.System);

    /// <summary>Whether the store saves it.</summary>
    public virtual bool IsSaved => false;

    /// <summary>
    /// Completes once restored times can be believed: at once, unless the computer's clock isn't synchronised, when it
    /// waits until it is, or for 2 minutes (Q419). A module that restored timers holds them until then, and asks for a
    /// flush to set them going.
    /// </summary>
    public virtual Task ClockReady => Task.CompletedTask;

    /// <summary>
    /// Until when, in UTC, a module holds reports that something didn't come: for <c>standby-grace</c> under
    /// <c>defaults</c>, after a standby pipeline takes over on another daemon, which took a few seconds in which nothing
    /// could be seen (standby.md, Q576). Null when there's no such grace.
    /// </summary>
    public virtual DateTime? QuietUntil => null;

    /// <summary>
    /// Whether its pipeline merges its state with the same pipeline on other daemons (<c>merge = on</c>, merging.md):
    /// its <see cref="Counters{TKey}"/> and <see cref="Latest{TKey, TValue}"/> then merge with theirs, and
    /// <see cref="Owners"/> says which daemon acts on each key.
    /// </summary>
    public virtual bool Merges => false;

    /// <summary>This daemon's ID, which its writes to merging containers are made under: "here" when nothing merges.</summary>
    public virtual string Replica => "here";

    /// <summary>Which daemon acts on each key (merging.md, Q592): this one, for every key, unless the pipeline merges.</summary>
    public virtual StateOwners Owners => _alone ??= StateOwners.Alone(Replica);

    private StateOwners? _alone;

    /// <summary>The hybrid clock that stamps writes to its latest values (Q589).</summary>
    public virtual HybridClock Clock => _clock ??= new HybridClock(Time);

    private HybridClock? _clock;

    /// <summary>How long a removal from a latest value is kept as a tombstone (<c>merge-tombstones</c>, Q596).</summary>
    public virtual TimeSpan TombstonesKept => TimeSpan.FromDays(7);

    /// <summary>
    /// State that the pipeline's modules share, kept with the pipeline's own, such as a merged pipeline's Bayes trees
    /// (merging.md, Q597); null when the pipeline's state isn't saved.
    /// </summary>
    public virtual ModuleState? Pipeline => null;

    /// <summary>The most its state may take to write, from <c>state-memory</c> under <c>defaults</c> (Q503).</summary>
    public virtual long Limit => long.MaxValue;

    /// <summary>What its containers took to write, as last written (<see cref="StateContainer.Bytes"/>). Zero when it isn't saved.</summary>
    public long Bytes
    {
        get
        {
            lock (Sync)
                return _containers.Values.Sum(c => c.Bytes);
        }
    }

    /// <summary>Its containers, by name.</summary>
    public IReadOnlyList<StateContainer> Containers
    {
        get
        {
            lock (Sync)
                return [.. _containers.Values];
        }
    }

    /// <summary>The clock its entries' times are read from.</summary>
    internal TimeProvider Time { get; }

    /// <summary>Held while a container changes or is written, so a source's state can be written from another thread.</summary>
    internal Lock Sync { get; } = new();

    /// <summary>Whether anything changed since the store last wrote it.</summary>
    internal bool HasChanges => _hasChanges;

    /// <summary>
    /// The map called <paramref name="name"/>, filled from saved state the first time it's opened, if there is any of
    /// the same shape. Opening it again gives the same map; with another shape, it's emptied first, with a notice.
    /// </summary>
    /// <exception cref="NotSupportedException">The key or value is of a type state can't keep.</exception>
    public StateMap<TKey, TValue> Map<TKey, TValue>(string name, StateOptions? options = null)
        where TKey : notnull =>
        Open(name, options ?? StateOptions.Default, o => new StateMap<TKey, TValue>(this, name, o));

    /// <summary>
    /// The value called <paramref name="name"/>, filled from saved state the first time it's opened, if there is any of
    /// the same shape.
    /// </summary>
    /// <exception cref="NotSupportedException">The value is of a type state can't keep.</exception>
    public StateValue<T> Value<T>(string name, StateOptions? options = null) =>
        Open(name, options ?? StateOptions.Default, o => new StateValue<T>(this, name, o));

    /// <summary>
    /// The counters called <paramref name="name"/>, a counter for each key, which merge with other daemons' when the
    /// pipeline merges (merging.md, Q588).
    /// </summary>
    /// <exception cref="NotSupportedException">The key is of a type state can't keep.</exception>
    public StateCounters<TKey> Counters<TKey>(string name, StateOptions? options = null)
        where TKey : notnull =>
        Open(name, options ?? StateOptions.Default, o => new StateCounters<TKey>(this, name, o));

    /// <summary>
    /// The latest values called <paramref name="name"/>, a value for each key where the latest write wins, which merge
    /// with other daemons' when the pipeline merges (merging.md, Q588).
    /// </summary>
    /// <exception cref="NotSupportedException">The key or value is of a type state can't keep.</exception>
    public StateLatest<TKey, TValue> Latest<TKey, TValue>(string name, StateOptions? options = null)
        where TKey : notnull =>
        Open(name, options ?? StateOptions.Default, o => new StateLatest<TKey, TValue>(this, name, o));

    /// <summary>Removes every entry of every container, as when its state is cleared.</summary>
    public void Clear()
    {
        foreach (var container in Containers)
            container.RemoveAll();
    }

    private TContainer Open<TContainer>(string name, StateOptions options, Func<StateOptions, TContainer> make)
        where TContainer : StateContainer
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (Sync)
        {
            _containers.TryGetValue(name, out var existing);
            if (existing is TContainer same)
            {
                if (!string.Equals(same.Shape, options.Shape, StringComparison.Ordinal))
                {
                    if (same.Count > 0)
                        Notice($"forgot its {name}, which was for {same.Shape ?? "no shape"}, as it's now for {options.Shape ?? "no shape"}");
                    same.RemoveAll();
                }
                same.Options = options;
                return same;
            }
            var made = make(options);
            _containers[name] = made;
            Opened(made, existing);
            return made;
        }
    }

    /// <summary>
    /// A container was opened for the first time: the store fills it from what it saved, or from
    /// <paramref name="before"/>, a container of the same name holding another type, as after a plugin was reloaded.
    /// </summary>
    internal virtual void Opened(StateContainer container, StateContainer? before)
    {
    }

    /// <summary>Says something about the module's state, such as what was dropped.</summary>
    internal virtual void Notice(string text)
    {
    }

    /// <summary>
    /// Called just before the store writes the module's state: on the module's turn, between messages, or for a source
    /// on the store's own thread. A module that keeps its own copy of what it remembers can bring its containers up to
    /// date here, once a flush, rather than at every change. It calls <see cref="Pending"/> when its copy changes.
    /// </summary>
    public Action? Writing { get; set; }

    /// <summary>Says the module has changes that <see cref="Writing"/> puts into its containers at the next flush.</summary>
    public void Pending()
    {
        if (IsSaved && !_hasChanges)
            Changed();
    }

    /// <summary>Something changed since the store last wrote it.</summary>
    internal virtual void Changed() => _hasChanges = true;

    /// <summary>The store has taken what changed.</summary>
    internal void Written() => _hasChanges = false;
}

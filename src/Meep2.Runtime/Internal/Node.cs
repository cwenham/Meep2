using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Shared;

namespace Meep2.Runtime.Internal;

/// <summary>One module's place in a running pipeline: its instances, its downstream modules and its counts.</summary>
internal abstract class Node(Pipeline pipeline, NodeSpec spec)
{
    private NodeSpec _spec = Joining(pipeline, spec);

    // The levels, as bits, that the module has said it can't lower a message from (Lowering).
    private int _said;

    public Pipeline Pipeline { get; } = pipeline;

    /// <summary>The message the module is handling now and the span tracing it, if tracing is on (OpenTelemetry).</summary>
    public (Message Message, System.Diagnostics.Activity Span)? Handling { get; set; }

    /// <summary>
    /// The most sensitive message the module has taken, for what it makes that says nothing of where it came from: a
    /// message it emits with no parents as it's flushed or from another thread, or a fault that isn't about one message.
    /// Either may quote anything the module has taken. A source takes none.
    /// </summary>
    public virtual Sensitivity HighestTaken => Sensitivity.Benign;

    /// <summary>Counts a level as taken, as that of what the module before it, whose state it has, took.</summary>
    protected virtual void Remembers(Sensitivity level)
    {
    }

    /// <summary>How sensitive something it says of itself may be: anything it has taken, or makes, may be quoted in it.</summary>
    public Sensitivity MayQuote => SensitivityLevels.Said(SensitivityLevels.Highest(Info.Sensitivity, HighestTaken), SensitivityLevels.Highest(TakenElsewhere, _made));

    // The most sensitive message its module has said it was making, which its state may be about too, as a Watch's is.
    private volatile Sensitivity _made = Sensitivity.Unmarked;

    /// <summary>Counts how sensitive a message the module makes is, as it says itself.</summary>
    public void Makes(Sensitivity level)
    {
        if (level > _made)
            _made = level;
    }

    /// <summary>
    /// The most sensitive thing the module has taken other than in a message, such as a marked file
    /// (<see cref="ModuleContext.Taken"/>); unmarked if none was.
    /// </summary>
    public Sensitivity TakenElsewhere => _takenElsewhere;

    private volatile Sensitivity _takenElsewhere = Sensitivity.Unmarked;

    /// <summary>Counts something the module has taken other than in a message.</summary>
    public void Takes(Sensitivity level)
    {
        if (level <= TakenElsewhere)
            return;
        _takenElsewhere = level;
        Remembers(level);
    }

    /// <summary>How the module was added. A change to the running pipeline can replace it (goal 4).</summary>
    public NodeSpec Spec
    {
        get => _spec;
        protected set
        {
            _spec = Joining(Pipeline, value);
            Label = value.Info.ToString();
            Volatile.Write(ref _said, 0);
        }
    }

    // What the line's @expose may use depends on what this pipeline holds.
    private static NodeSpec Joining(Pipeline pipeline, NodeSpec spec)
    {
        if (!spec.Options.Exposed.IsNone)
            spec.Options.Exposed.WhyNotHeld = level => pipeline.Lowering.WhyNotHeld(level);
        return spec;
    }

    /// <summary>Whether to say that the module can't lower messages of <paramref name="level"/>: true once, until its line changes.</summary>
    public bool FirstNotLowered(Sensitivity level) => First(1 << ((int)level + 1));

    /// <summary>Whether to say that errors too sensitive for the module to let out pass it by: true once, until its line changes.</summary>
    public bool FirstErrorNotCleared() => First(1 << 8);

    /// <summary>Whether to say that the module's state is no longer saved, as it has taken a grave message: true once, until its line changes.</summary>
    public bool FirstNotSaved() => First(1 << 9);

    private const int StaysHere = 1 << 10;

    /// <summary>
    /// Whether the module's state is no longer copied to the group's other daemons, as it became too sensitive for its
    /// line (<see cref="State.StateCopies"/>): once it is, that lasts until its line changes, so a follower isn't sent parts of it.
    /// </summary>
    public bool StateStaysHere => (Volatile.Read(ref _said) & StaysHere) != 0;

    /// <summary>Stops copying the module's state: true the first time, until its line changes.</summary>
    public bool KeepStateHere() => First(StaysHere);

    // Whether something the module says once hasn't been said since its line last changed; each has a bit of its own.
    private bool First(int bit) => (Volatile.Read(ref _said) & bit) == 0 && (Interlocked.Or(ref _said, bit) & bit) == 0;

    public ModuleInfo Info => Spec.Info;

    /// <summary>
    /// The key tools know the module by, such as <c>m3</c>, which lasts while its number changes, or null if nothing has
    /// given it one (<see cref="Pipeline.NameModules"/>). Put on its telemetry as <c>meep.module.key</c>.
    /// </summary>
    public string? Key { get; set; }

    // The module's state, for each of its inflections ("" for none), made as the module first asks for it.
    private Dictionary<string, Meep2.SDK.State.ModuleState> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// The state of the module's inflection <paramref name="inflection"/>: saved with the pipeline's if the pipeline
    /// saves its state and the module doesn't say <c>@state=none</c>, otherwise in memory (state-store.md). An
    /// inflection that keeps its state as another does gets that one's (<see cref="KeepsStateAsAttribute"/>).
    /// </summary>
    public Meep2.SDK.State.ModuleState StateFor(string? inflection)
    {
        inflection = Array.Find(Spec.Inflections, i => i.Info.Inflection == inflection)?.StateName ?? inflection;
        lock (_states)
        {
            if (!_states.TryGetValue(inflection ?? "", out var state))
            {
                state = Pipeline.Store is { } store && Spec.Options.State != StateKeeping.None
                    ? new State.SavedModuleState(store, this, inflection, Pipeline.Options.Time)
                    : Meep2.SDK.State.ModuleState.InMemory(Pipeline.Options.Time);
                _states[inflection ?? ""] = state;
            }
            return state;
        }
    }

    /// <summary>The module's states that the store saves.</summary>
    public IReadOnlyList<State.SavedModuleState> SavedStates()
    {
        lock (_states)
            return [.. _states.Values.OfType<State.SavedModuleState>()];
    }

    /// <summary>Whether any of the module's state was filled from what was saved.</summary>
    public bool Restored => SavedStates().Any(s => s.Restored);

    /// <summary>Whether the module has used the state kept under this inflection's name.</summary>
    public bool Touched(string? inflection)
    {
        lock (_states)
            return _states.ContainsKey(inflection ?? "");
    }

    /// <summary>
    /// While the pipeline changes: what's saved for the module that it hasn't opened, by inflection and name, whatever
    /// its number is by then (<see cref="State.StateChange"/>). Null otherwise, when the store has it by number.
    /// </summary>
    public Dictionary<(string? Inflection, string Name), Meep2.Codec.State.SavedContainer>? Unopened { get; set; }

    /// <summary>Everything in the module's saved state as it was taken out of the running pipeline, as chunks, once it has finished.</summary>
    public IReadOnlyList<byte[]>? LastState { get; private set; }

    /// <summary>Keeps the module's saved state as it is now it has finished, before its instances are disposed (<see cref="LastState"/>).</summary>
    protected void KeepLastState()
    {
        if (Pipeline.Store is not { } store)
            return;
        var now = Pipeline.Options.Time.GetUtcNow().UtcDateTime;
        LastState = [.. SavedStates().SelectMany(state => state.Collect(all: true, now, store.WriteOptions))];
    }

    /// <summary>Takes over the state of the module this one replaces, so a module made again with new parameters keeps it, as its shape allows.</summary>
    public void AdoptStates(Node old)
    {
        lock (old._states)
            _states = new Dictionary<string, Meep2.SDK.State.ModuleState>(old._states, StringComparer.Ordinal);
        Remembers(old.HighestTaken);
        Takes(old.TakenElsewhere);
    }

    /// <summary>How long the module takes to handle each message (<see cref="HandlingTimes"/>).</summary>
    public TimingRecorder Timing { get; } = new();

    /// <summary>The module's counts of messages and bytes.</summary>
    public NodeCounters Counters { get; } = new();

    /// <summary>The debug taps on the module.</summary>
    public TapList Taps { get; } = new();

    /// <summary>Where the module listens, and its counts by where its messages arrive from and go to.</summary>
    public PeerCounts PeerCounts { get; } = new();

    /// <summary>
    /// Where messages this module sends come from, for another Meep host (<see cref="ModuleContext.Origin"/>), made
    /// once for each host ID and key it has.
    /// </summary>
    public string? Origin => PeerCounts.OriginOf(Pipeline.Options.HostId, Pipeline.Name, Key);

    /// <summary>The module's instances now: one for a source, one for each inflection otherwise.</summary>
    public abstract IEnumerable<AModule> Instances { get; }

    /// <summary>The module as people see it, as in "Fetch #2", kept so metrics don't make it again for each message.</summary>
    public string Label { get; private set; } = spec.Info.ToString();

    /// <summary>Whether a change to the running pipeline has taken the module out.</summary>
    public bool IsRemoved { get; protected set; }

    public NodeOptions Options => Spec.Options;

    /// <summary>The error policy for this module: its own, or the pipeline's.</summary>
    public ErrorPolicy Policy => Options.ErrorPolicy ?? Pipeline.Options.ErrorPolicy;

    private volatile Fanout _links = Fanout.None;

    /// <summary>The modules this one feeds.</summary>
    public InflectionNode[] Downstream => _links.Targets;

    /// <summary>The modules this one feeds, with which of each one's inputs it is. Replaced whole, so a reader sees one or the other.</summary>
    public Fanout Links
    {
        get => _links;
        set => _links = value;
    }

    /// <summary>Makes the module's instances. Called when the pipeline starts.</summary>
    public abstract void CreateModule();

    /// <summary>Disposes the module's instances when the pipeline finishes.</summary>
    public abstract ValueTask DisposeModuleAsync();

    /// <summary>
    /// Takes a new spec for the same module, as when its line was edited: new options, identity and factories, and if
    /// <paramref name="reconfigure"/> is set, new parameters for its running instances, which keep their state if they
    /// take them (<see cref="IReconfigurable{TParameters}"/>) and are replaced otherwise.
    /// </summary>
    /// <returns>Whether every instance kept its state.</returns>
    public abstract Task<bool> UpdateAsync(NodeSpec next, bool reconfigure);

    /// <summary>Offers an instance new parameters, returning whether it took them. A hook that throws counts as no.</summary>
    protected bool TryReconfigure(AModule module, InflectionSpec old, InflectionSpec next)
    {
        if (next.Reconfigure is not { } reconfigure)
            return false;
        try
        {
            return reconfigure(module, old.Parameters, next.Parameters);
        }
        catch (Exception exception)
        {
            Pipeline.ReportFault(next.Info, $"{Describe(next.Info)} couldn't take its new parameters, so it's replaced", exception);
            return false;
        }
    }

    public ModuleStats GetStats() => Counters.Read(Queued);

    /// <summary>How many messages are waiting for the module now.</summary>
    public virtual long Queued => 0;

    protected static AModule CreateInstance(InflectionSpec inflection)
    {
        AModule? module;
        try
        {
            module = inflection.Create();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Couldn't create {Describe(inflection.Info)}: {exception.Message}", exception);
        }
        return module ?? throw new InvalidOperationException($"Couldn't create {Describe(inflection.Info)}: its factory returned null.");
    }

    protected async ValueTask DisposeInstanceAsync(AModule? module, string problem)
    {
        try
        {
            switch (module)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        catch (Exception exception)
        {
            Pipeline.ReportFault(Info, problem, exception);
        }
    }

    /// <summary>A module, with its inflection if it's one of several: "Fetch #2 (HTTP)".</summary>
    protected static string Describe(ModuleInfo info) =>
        info.Inflection is { } inflection && inflection != info.Verb ? $"{info} ({inflection})" : info.ToString();

    /// <summary>A duration as Meeplang writes it: 250ms, 5s, 2m.</summary>
    internal static string Describe(TimeSpan duration) => DurationText.Write(duration);
}

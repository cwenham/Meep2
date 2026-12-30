using System.Collections.Concurrent;
using Meep2.Runtime.Internal;
using Meep2.Runtime.Verifying;
using Meep2.SDK.Hashing;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime;

/// <summary>
/// A graph of modules that messages flow through. Make one with <see cref="PipelineBuilder"/>, then call
/// <see cref="RunAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each module runs on its own task and handles one message at a time, in order, so branches run in parallel.
/// Emitting never waits: when a module's buffer is full, its oldest message is dropped.
/// </para>
/// <para>The pipeline halts once every source has finished and every message has left it.</para>
/// <para>
/// A module's verb can route between several inflections. A message no inflection takes becomes an error (Q54).
/// Expired messages stop at the next module unless it accepts them, and errors follow the
/// <see cref="ErrorPolicy"/>.
/// </para>
/// </remarks>
public sealed class Pipeline : IAsyncDisposable
{
    private const int NotStarted = 0;
    private const int Running = 1;
    private const int Finished = 2;

    // Stops a message going round forever in a loop of modules that all pass it on without taking it in.
    private const int MaxForwardDepth = 256;

    // The pipelines running in this process, for OpenTelemetry's metrics.
    private static readonly ConcurrentDictionary<Pipeline, byte> s_running = new();

    // The modules and how they're connected. A change to the running pipeline replaces these whole (goal 4).
    private volatile Node[] _nodes = [];
    private volatile InflectionNode[] _inflections = [];
    private volatile SourceNode[] _sources = [];
    private volatile Dictionary<ModuleInfo, Node> _nodesByModule = [];
    private volatile HashSet<ModuleInfo> _sourceInfos = [];
    private volatile SourceWindow? _sourceWindow;
    private volatile Layout _layout = new([], []);
    private readonly SemaphoreSlim _changing = new(1, 1);
    private readonly InFlightCounter _inFlight = new();
    private long _busy;
    private TaskCompletionSource? _quiet;
    private long _kept;
    private readonly CancellationTokenSource _stopSources = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly TaskCompletionSource _halted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;
    private int _stopping;
    private volatile bool _aborting;
    private string? _stoppedBecause;

    internal Pipeline(string name, PipelineOptions options, NodeSpec[] specs, (ModuleInfo From, ModuleInfo To)[] connections, IDisposable[]? resources = null)
    {
        Adopt(resources ?? []);
        if (options.DrainTimeout < TimeSpan.Zero && options.DrainTimeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(options), options.DrainTimeout, "DrainTimeout can't be negative, except Timeout.InfiniteTimeSpan.");

        Name = name;
        Options = options;
        Gates = new Gatekeeper(() => Options, () => Credential);
        Discretion = new Discretion(this);
        Lowering = new Lowering(this);
        Clearing = new Clearing(this);
        Credential = PipelineCredentials.Verify(options, Gates.Store);
        AbortToken = _abort.Token;
        StoppingToken = _stopSources.Token;

        var nodes = new Node[specs.Length];
        for (var i = 0; i < specs.Length; i++)
            nodes[i] = NewNode(specs[i], options);
        Wire(nodes, specs, connections);
        Install(nodes, specs, options, kept: null);
    }

    private Node NewNode(NodeSpec spec, PipelineOptions options)
    {
        if (spec.Options.Lossless)
            HasLossless = true;
        return spec.IsSource ? new SourceNode(this, spec) : new InflectionNode(this, spec, spec.Options.BufferSize ?? options.BufferSize);
    }

    // Points each module at the ones it feeds. Specs are what the modules are to be: a kept module takes its new
    // spec a little later, between messages. A link between two modules that were linked before keeps its count.
    private static void Wire(Node[] nodes, NodeSpec[] specs, (ModuleInfo From, ModuleInfo To)[] connections)
    {
        var byInfo = new Dictionary<ModuleInfo, Node>();
        for (var i = 0; i < nodes.Length; i++)
            byInfo[specs[i].Info] = nodes[i];

        // A module's inputs are numbered by the order of the modules feeding it, as the connections list them.
        var inputs = new Dictionary<Node, Dictionary<Node, int>>();
        var downstream = new Dictionary<Node, List<InflectionNode>>();
        foreach (var (from, to) in connections)
        {
            var upstream = byInfo[from];
            var target = byInfo[to];
            if (!downstream.TryGetValue(upstream, out var targets))
                downstream[upstream] = targets = [];
            targets.Add((InflectionNode)target);
            if (!inputs.TryGetValue(target, out var numbers))
                inputs[target] = numbers = [];
            numbers.TryAdd(upstream, numbers.Count + 1);
        }
        foreach (var node in nodes)
        {
            if (!downstream.TryGetValue(node, out var targets))
            {
                node.Links = Fanout.None;
                continue;
            }
            var before = node.Links;
            var counts = new LinkCount[targets.Count];
            for (var i = 0; i < counts.Length; i++)
            {
                var kept = Array.IndexOf(before.Targets, targets[i]);
                var same = targets.IndexOf(targets[i]); // a link listed twice is still one link
                counts[i] = same < i ? counts[same] : kept >= 0 ? before.Counts[kept] : new LinkCount();
            }
            node.Links = new Fanout([.. targets], [.. targets.Select(target => inputs[target][node])], counts);
        }
    }

    // Makes these the pipeline's modules. Kept modules can still be found by their old identities, which messages
    // they emitted before the change record.
    private void Install(Node[] nodes, NodeSpec[] specs, PipelineOptions options, IEnumerable<(ModuleInfo Old, Node Node)>? kept)
    {
        var byModule = new Dictionary<ModuleInfo, Node>(nodes.Length);
        foreach (var (old, node) in kept ?? [])
        {
            byModule[old] = node;
            foreach (var inflection in node.Spec.Inflections)
                byModule.TryAdd(inflection.Info, node);
        }
        for (var i = 0; i < nodes.Length; i++)
        {
            byModule[specs[i].Info] = nodes[i];
            foreach (var inflection in specs[i].Inflections)
                byModule[inflection.Info] = nodes[i];
        }
        _nodesByModule = byModule;
        _sourceInfos = [.. specs.Where(spec => spec.IsSource).Select(spec => spec.Info)];
        _sourceWindow = options.ErrorPolicy.StopPipelineAtPercent is null ? null : _sourceWindow ?? new SourceWindow(ErrorPolicy.StopPipelineWindow);
        _inflections = [.. nodes.OfType<InflectionNode>()];
        _sources = [.. nodes.OfType<SourceNode>()];
        _nodes = nodes;
        _layout = new Layout(nodes, [.. specs.Select(spec => spec.Info)]);
    }

    /// <summary>The pipeline's state store, while it runs, if its state is saved (<see cref="PipelineOptions.State"/>).</summary>
    internal State.PipelineStore? Store { get; private set; }

    /// <summary>
    /// Writes what changed in the modules' state since the last flush, as the store's timer does every
    /// <see cref="StateSettings.Flush"/>: a test or a host can call it to write now. Not while the pipeline changes.
    /// </summary>
    public async Task FlushStateAsync()
    {
        if (Store is not { } store || Volatile.Read(ref _state) != Running)
            return;
        await _changing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _state) == Running)
                await store.CycleAsync(_nodes, final: false).ConfigureAwait(false);
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>Flushes each module that restored state, once the clock can be believed, so it sets its restored timers going (Q419).</summary>
    internal async Task FlushRestoredAsync()
    {
        foreach (var node in _inflections.Where(n => n.Restored))
        {
            if (Volatile.Read(ref _state) != Running || !TryHold())
                return;
            try
            {
                await node.FlushAsync(finishing: false).ConfigureAwait(false);
            }
            finally
            {
                ReleaseHold();
            }
        }
    }

    /// <summary>Whether it merges its state with the same pipeline on the other members of its group (merging.md, Q587).</summary>
    public bool RunsMerged => Store?.Merge is not null;

    // Whether its settings ask it to merge, and it could. It joins as it starts, so after a live change to merge = on
    // this isn't what it does until it restarts.
    private bool AsksToMerge => Options is { Merge: true, MergeGroup: not null, State: not null, Dry: DryRun.Off } && !RunsAsStandby;

    /// <summary>Whom it merges with, for people, or null.</summary>
    public string? MergeNote => RunsMerged ? Options.MergeGroup!.Describe(Name) : null;

    /// <summary>
    /// Merges chunks another member of its group wrote into the running containers, each on its module's turn; holds
    /// those for containers not opened yet (merging.md).
    /// </summary>
    internal async Task<int?> MergeAsync(IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool whole, string textHash)
    {
        if (Store is not { } store || store.Merge is null)
            return 0;

        // Not during a live change, which moves the modules' numbers: a chunk goes in by the text it was numbered by.
        await _changing.WaitAsync().ConfigureAwait(false);
        try
        {
            return store.TextHash == textHash ? await MergeAsync(store, chunks, whole).ConfigureAwait(false) : null;
        }
        finally
        {
            _changing.Release();
        }
    }

    private async Task<int> MergeAsync(State.PipelineStore store, IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool whole)
    {
        var merged = 0;
        foreach (var memory in chunks)
        {
            var chunk = memory.ToArray();
            Meep2.Codec.State.ContainerId id;
            try
            {
                var info = Meep2.Codec.State.StateFrames.InfoOf(chunk);
                if (info.IsSetAside)
                    continue; // of a module neither has now
                id = info.Id;
            }
            catch (Meep2.Codec.RecordingFormatException)
            {
                continue;
            }
            if (id.Number == State.SavedModuleState.SharedNumber)
            {
                var shared = store.SharedState;
                if (shared.Find(id.Name) is { Merges: true } held)
                    merged += shared.MergeChunk(held, chunk, whole);
                else
                    store.Hold(id, chunk, whole);
                continue;
            }
            var node = _nodes.FirstOrDefault(n => n.Info.Number == id.Number && string.Equals(n.Info.Verb, id.Verb, StringComparison.Ordinal));
            if (node is null || node.Spec.Options.State != StateKeeping.Saved)
                continue;
            var state = node.SavedStates().FirstOrDefault(s => s.Inflection == id.Inflection);
            if (state?.Find(id.Name) is not { } container)
            {
                store.Hold(id, chunk, whole);
                continue;
            }
            if (!container.Merges)
                continue;
            if (node is InflectionNode inflection && Volatile.Read(ref _state) == Running && TryHold())
            {
                try
                {
                    await inflection.OnTurnAsync(() =>
                    {
                        merged += state.MergeChunk(container, chunk, whole);
                        return ValueTask.CompletedTask;
                    }).ConfigureAwait(false);
                }
                finally
                {
                    ReleaseHold();
                }
            }
            else
            {
                merged += state.MergeChunk(container, chunk, whole);
            }
        }
        return merged;
    }

    /// <summary>The containers of its state, as they are while it runs, for reports (merging.md, Q601).</summary>
    public IReadOnlyList<LiveContainer> LiveContainers()
    {
        if (Store is not { } store)
            return [];
        var live = new List<LiveContainer>();
        if (store.SharedIfMade is { } shared)
            live.AddRange(shared.Containers.Select(c => new LiveContainer(State.SavedModuleState.SharedNumber, "Pipeline", null, c, shared.Owners, shared.Merges && c.Merges)));
        foreach (var node in _nodes)
        {
            foreach (var state in node.SavedStates())
                live.AddRange(state.Containers.Select(c => new LiveContainer(node.Info.Number, node.Info.Verb, state.Inflection, c, state.Owners, state.Merges && c.Merges)));
        }
        return live;
    }

    /// <summary>The pipelines running in this process now.</summary>
    internal static ICollection<Pipeline> AllRunning => s_running.Keys;

    internal IReadOnlyList<Node> Nodes => _nodes;

    /// <summary>The pipeline's modules, in the order they were added, or as the last change to it has them.</summary>
    public IReadOnlyList<ModuleInfo> Modules => _layout.Modules;

    /// <summary>Whether the pipeline has started and hasn't finished.</summary>
    public bool IsRunning => Volatile.Read(ref _state) == Running;

    /// <summary>Completes when the pipeline has finished running and its modules are disposed.</summary>
    public Task Completion => _finished.Task;

    /// <summary>The pipeline's name.</summary>
    public string Name { get; }

    /// <summary>Settings for the whole pipeline. A change to the running pipeline can replace them.</summary>
    public PipelineOptions Options { get; private set; }

    /// <summary>What the pipeline says of its messages in its log, its traces and its notices.</summary>
    internal Discretion Discretion { get; }

    /// <summary>Whether its lines may say that what they make is less sensitive than what it's made from.</summary>
    internal Lowering Lowering { get; }

    /// <summary>Whether its messages may leave it where its modules would let them out.</summary>
    internal Clearing Clearing { get; }

    /// <summary>How sensitive the files and databases its modules name are marked as, now.</summary>
    internal MarkedPlaces Marks => new(Options, Name);

    /// <summary>What the pipeline's gates need, against its trust store and its own <c>#permission</c> directives.</summary>
    internal Gatekeeper Gates { get; }

    /// <summary>
    /// The pipeline's own credential, as the runtime verified it when the pipeline started or its options last changed
    /// it (Q252). Every message a source emits descends from it; one sent in from outside doesn't. Gates judge messages
    /// that descend from an earlier one by this one (Q811), so a change sets it before <see cref="Gatekeeper.OptionsChanged"/>.
    /// </summary>
    internal VerifiedMessage Credential { get; private set; }

    /// <summary>
    /// The runtime's verification of the pipeline's own credential (Q252), which every message from its sources descends
    /// from. A host sends a message in as the pipeline's own with <see cref="Inject(ModuleInfo, Message, VerifiedMessage?)"/>.
    /// </summary>
    public VerifiedMessage OwnCredential => Credential;

    /// <summary>Cancelled when the pipeline gives up waiting for messages to finish. Modules receive it.</summary>
    internal CancellationToken AbortToken { get; }

    /// <summary>Cancelled when the pipeline is asked to stop.</summary>
    internal CancellationToken StoppingToken { get; }

    /// <summary>What the pipeline's modules share by name (<see cref="ModuleContext.Shared"/>).</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<string, object> Shared { get; } = new(StringComparer.Ordinal);

    internal bool IsAborting => _aborting;

    /// <summary>
    /// Whether any of its modules never drops, as below a replay (<see cref="NodeOptions.Lossless"/>, Q447), so the
    /// modules above them wait for room. Once set, it stays set.
    /// </summary>
    internal bool HasLossless { get; private set; }

    /// <summary>
    /// Why the error policy stopped the pipeline, such as "12 of the last 100 messages from its sources ended in
    /// unhandled errors", or null if it didn't.
    /// </summary>
    public string? StoppedBecause => Volatile.Read(ref _stoppedBecause);

    private volatile bool _standingBy;
    private volatile bool _standbyLost;

    /// <summary>Whether it's a standby pipeline waiting to run here, following its state from the daemon that runs it (standby.md).</summary>
    public bool IsStandingBy => _standingBy;

    /// <summary>
    /// Whether it stopped because this daemon is no longer to run it, as a standby pipeline (standby.md): its host
    /// builds it again, to stand by.
    /// </summary>
    public bool StandbyLost => _standbyLost;

    /// <summary>Whether it runs as standby here: it says so, and the daemon has a group to stand by in and saves its state.</summary>
    public bool RunsAsStandby => Options is { Standby: true, StandbyGroup: not null, State: not null, Dry: DryRun.Off };

    /// <summary>What it's doing as a standby pipeline, for people, or null.</summary>
    public string? StandbyNote => RunsAsStandby ? Options.StandbyGroup!.Describe(Name) : null;

    /// <summary>Counts for one module since the pipeline started.</summary>
    public ModuleStats GetStats(ModuleInfo module) => NodeOf(module).GetStats();

    /// <summary>
    /// How long one module has taken to handle each message since the pipeline started, as a histogram that merges
    /// with other modules' (<see cref="HandlingTimes"/>). Sources handle no messages, so theirs stays empty.
    /// </summary>
    public HandlingTimes GetHandlingTimes(ModuleInfo module) => NodeOf(module).Timing.Snapshot();

    /// <summary>
    /// How long one module has spent handling messages since the pipeline started: the sum of its
    /// <see cref="GetHandlingTimes"/>, without the work of making the histogram. Its rate of change is how busy the
    /// module is, from 0 to 1 for each message it handles at once.
    /// </summary>
    public TimeSpan GetBusyTime(ModuleInfo module) => NodeOf(module).Timing.Total;

    /// <summary>
    /// Every module's counts, busy time and bytes, in one pass, in the order of <see cref="Modules"/>: what
    /// <see cref="GetStats"/>, <see cref="GetBusyTime"/> and <see cref="GetTraffic"/> give for each, for a tool that
    /// reads them all often.
    /// </summary>
    public IReadOnlyList<ModuleReading> ReadModules()
    {
        var layout = _layout;
        var readings = new ModuleReading[layout.Nodes.Length];
        for (var i = 0; i < readings.Length; i++)
        {
            var node = layout.Nodes[i];
            readings[i] = new ModuleReading(layout.Modules[i], node.GetStats(), node.Counters.Traffic, node.Timing.Total, node is SourceNode);
        }
        return readings;
    }

    /// <summary>Whether a module is one of the pipeline's sources, which emit messages of their own.</summary>
    public bool IsSource(ModuleInfo module) => NodeOf(module) is SourceNode;

    /// <summary>
    /// Bytes one module has read from the network and written to it since the pipeline started, as it counted them
    /// (<see cref="ModuleContext.CountBytes"/>). Nothing for a module that doesn't talk to the network.
    /// </summary>
    public ModuleTraffic GetTraffic(ModuleInfo module) => NodeOf(module).Counters.Traffic;

    /// <summary>Where the pipeline's modules are listening now, as each says it (<see cref="ModuleContext.Listening(string?)"/>).</summary>
    public IReadOnlyList<ListeningAt> GetListening()
    {
        var layout = _layout;
        var listening = new List<ListeningAt>();
        for (var i = 0; i < layout.Nodes.Length; i++)
        {
            if (layout.Nodes[i].PeerCounts.ListeningAt is { } at)
                listening.Add(new ListeningAt(layout.Modules[i], at.Address, at.Service));
        }
        return listening;
    }

    /// <summary>
    /// What one module has received from each place, as it counted them (<see cref="ModuleContext.Arrival"/>): from
    /// other Meep hosts by origin, and from elsewhere by the client's address. Nothing for a module that counts none.
    /// </summary>
    public IReadOnlyList<PeerCount> GetArrivals(ModuleInfo module) => NodeOf(module).PeerCounts.Arrivals?.Read() ?? [];

    /// <summary>
    /// What one module has sent to each place, by the host and port it connected to, as it counted them
    /// (<see cref="ModuleContext.Destination"/>). Nothing for a module that counts none.
    /// </summary>
    public IReadOnlyList<PeerCount> GetDestinations(ModuleInfo module) => NodeOf(module).PeerCounts.Destinations?.Read() ?? [];

    /// <summary>
    /// For every module that has counted any, its arrivals (<paramref name="arrivals"/>) or its destinations, in the
    /// order of <see cref="Modules"/>.
    /// </summary>
    public IReadOnlyList<ModulePeers> ReadPeers(bool arrivals)
    {
        var layout = _layout;
        var read = new List<ModulePeers>();
        for (var i = 0; i < layout.Nodes.Length; i++)
        {
            if ((arrivals ? layout.Nodes[i].PeerCounts.Arrivals : layout.Nodes[i].PeerCounts.Destinations) is { } table)
                read.Add(new ModulePeers(layout.Modules[i], table.Read()));
        }
        return read;
    }

    /// <summary>
    /// Where the pipeline's modules send, as their parameters say (<see cref="ISendsTo"/>): an address that's the
    /// same for every message, or the expression that works it out for each, as written.
    /// </summary>
    public IReadOnlyList<SendingTo> GetSending()
    {
        var layout = _layout;
        var sending = new List<SendingTo>();
        for (var i = 0; i < layout.Nodes.Length; i++)
        {
            if (layout.Nodes[i].Instances.OfType<ISendsTo>().FirstOrDefault() is not { } sends)
                continue;
            var address = sends.Address;
            if (address.IsConstant)
            {
                if (address.Evaluate(null!) is { } fixedAddress)
                    sending.Add(new SendingTo(layout.Modules[i], fixedAddress, Computed: false));
            }
            else if (address.ToString() is { Length: > 0 } written)
            {
                sending.Add(new SendingTo(layout.Modules[i], written, Computed: true));
            }
        }
        return sending;
    }

    /// <summary>
    /// Gives modules the keys a tool knows them by, such as the daemon's graph keys, which last while their numbers
    /// change. They go on the modules' spans and metrics as <c>meep.module.key</c>, and on the identities their
    /// messages record (<see cref="ModuleInfo.Key"/>). A module not named keeps the key it had.
    /// </summary>
    public void NameModules(IReadOnlyDictionary<ModuleInfo, string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var (module, key) in keys)
        {
            if (_nodesByModule.TryGetValue(module, out var node))
                node.Key = key;
        }
        // Each identity a module has, one for each inflection and any from before a change, has its key too.
        foreach (var (module, node) in _nodesByModule)
            module.Key = node.Key;
    }

    /// <summary>
    /// The count for each link between the pipeline's modules since it started, grouped by the module each goes to,
    /// in the order of its inputs. A change to the running pipeline that keeps two linked modules keeps their link's
    /// count; a new link starts from zero.
    /// </summary>
    public IReadOnlyList<LinkStats> GetLinkStats()
    {
        var layout = _layout;
        var numbers = new Dictionary<Node, int>(layout.Nodes.Length);
        for (var i = 0; i < layout.Nodes.Length; i++)
            numbers[layout.Nodes[i]] = i;
        var links = new List<LinkStats>();
        for (var i = 0; i < layout.Nodes.Length; i++)
        {
            var fanout = layout.Nodes[i].Links;
            for (var j = 0; j < fanout.Targets.Length; j++)
            {
                // Mid-change, a module may feed one that isn't installed yet; it's counted from the next call. A link
                // listed twice is one link, with one count.
                if (numbers.TryGetValue(fanout.Targets[j], out var to) && Array.IndexOf(fanout.Targets, fanout.Targets[j]) == j)
                    links.Add(new LinkStats(layout.Modules[i], layout.Modules[to], fanout.Inputs[j], fanout.Counts[j].Carried, fanout.Counts[j].Errors));
            }
        }
        links.Sort((a, b) => a.To.Number != b.To.Number ? a.To.Number.CompareTo(b.To.Number) : a.Input.CompareTo(b.Input));
        return links;
    }

    // The modules, each with the identity the last change gave it, replaced together so they always match.
    private sealed record Layout(Node[] Nodes, ModuleInfo[] Modules);

    /// <summary>
    /// Opens a debug tap on a module: a copy of each message it emits or passes on, until the tap is disposed or the
    /// pipeline finishes (Q64). Taps never hold the pipeline up: see <see cref="Runtime.DebugTap"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline has finished.</exception>
    public DebugTap Tap(ModuleInfo module, DebugTapOptions? options = null)
    {
        var node = NodeOf(module);
        if (Volatile.Read(ref _state) == Finished)
            throw new InvalidOperationException($"{Name} has finished, so there's nothing to tap.");
        var tap = new DebugTap(node, options ?? new DebugTapOptions());
        node.Taps.Add(tap);
        if (Volatile.Read(ref _state) == Finished)
            tap.Complete(); // it finished while the tap was being added
        return tap;
    }

    /// <summary>
    /// Sends a new message into a running pipeline, as a test (Q72). It goes to a module as if it came from upstream,
    /// or, for a source, on downstream as if the source had emitted it. It's recorded as emitted by <see cref="Injector"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline isn't running.</exception>
    /// <exception cref="ArgumentException">
    /// The message has been emitted before, or it or an ancestor is a <see cref="VerifiedMessage"/> or a certificate
    /// proven by TLS, which only the pipeline's own modules may make.
    /// </exception>
    public void Inject(ModuleInfo module, Message message) => Inject(module, message, sender: null);

    /// <summary>
    /// Sends a new message into a running pipeline, as <see cref="Inject(ModuleInfo, Message)"/> does, descending from
    /// <paramref name="sender"/>'s verification, so it holds what the sender does (Q311): the pipeline's own
    /// (<see cref="OwnCredential"/>), for the daemon's own user, or a daemon client's, from <see cref="ClientGate"/>.
    /// </summary>
    /// <param name="module">The module to send it to.</param>
    /// <param name="message">A new message, with no parents.</param>
    /// <param name="sender">Who sent it, or null for nobody, so it holds nothing.</param>
    /// <exception cref="InvalidOperationException">The pipeline isn't running.</exception>
    /// <exception cref="ArgumentException">
    /// The message has been emitted before or has parents of its own, it or an ancestor is a verification or proof only
    /// the runtime may make, or <paramref name="sender"/> isn't this pipeline's own verification or a client's.
    /// </exception>
    public void Inject(ModuleInfo module, Message message, VerifiedMessage? sender)
    {
        ArgumentNullException.ThrowIfNull(message);
        var node = NodeOf(module);
        if (!IsRunning || Volatile.Read(ref _stopping) != 0)
            throw new InvalidOperationException($"{Name} isn't running, so it can't take a message.");
        if (message.IsStamped)
            throw new ArgumentException("Only a new message can be injected, not one that has been emitted before.", nameof(message));
        if (RuntimeOnly.IsIn(message))
            throw new ArgumentException("A message carrying a verification, or a certificate proven by TLS, can't be injected: only a pipeline's own Verify and Listens make them.", nameof(message));

        // A message sent in comes from outside the pipeline, so it holds only what whoever sent it does: the pipeline's
        // own credential for the daemon's user, a client's verified credential, or nothing.
        if (sender is not null)
        {
            if (!sender.IsGenuine || !sender.IsStamped || !(ReferenceEquals(sender, Credential) || ReferenceEquals(sender.EmittedBy, ClientGate.Emitter)))
                throw new ArgumentException("Only this pipeline's own verification, or a daemon client's, can send a message in.", nameof(sender));
            if (message.Parents.Count > 0)
                throw new ArgumentException("A message sent in with a sender can't have parents of its own.", nameof(message));
            message.SetParents(new Parents(sender));
            message.ExpiresTimestamp = Deadline.Earliest(message.ExpiresOn(Options.Time), sender.ExpiresOn(Options.Time));
            message.ExpiresClock = Options.Time;
        }
        List<TrackingScope>? created = null;
        Stamper.StampInjected(message, this, ref created);
        if (Tracing.IsOn)
            Tracing.Injected(this, message);
        if (node is InflectionNode target)
        {
            DeliverTo(target, message, depth: 0, input: 0, LinkCount.Nowhere);
        }
        else
        {
            node.Taps.Offer(message);
            Deliver(node, message);
        }
        TrackingScope.ReleaseAll(created);
    }

    /// <summary>What injected messages record as emitting them.</summary>
    public static ModuleInfo Injector { get; } = new(0, "Inject", "Inject");

    /// <summary>
    /// Changes the running pipeline into the one <paramref name="change"/> describes, without stopping it (goal 4).
    /// Modules it keeps carry on with their buffers, counts and taps. Those whose parameters changed are offered the
    /// new ones between two messages, and keep their state if they take them
    /// (<see cref="IReconfigurable{TParameters}"/>); otherwise they're replaced by new instances. New modules start,
    /// and modules left out stop taking messages, finish those they have, and are disposed.
    /// </summary>
    /// <remarks>
    /// A kept module is replaced as a whole, with fresh counts, if its inflections or its buffer's size changed. A
    /// message passing between two modules at the moment their connection changes may be abandoned.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The pipeline isn't running, or a new module couldn't be made. Nothing was changed.</exception>
    /// <exception cref="ArgumentException">The change keeps a module as something it can't be, such as a source as a module that handles messages.</exception>
    public async Task<PipelineChangeReport> ApplyAsync(PipelineChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsRunning || Volatile.Read(ref _stopping) != 0)
                throw new InvalidOperationException($"{Name} isn't running, so it can't be changed.");
            if (_standingBy)
                return ApplyStandingBy(change);
            // It can't halt while it changes. Counted as a source is, since the change waits for those it removes to
            // finish: a stop meanwhile must still see that only sources are left (LetSourcesFinish).
            _inFlight.AddSource();
            try
            {
                return await ApplyCoreAsync(change).ConfigureAwait(false);
            }
            finally
            {
                ReleaseSource();
            }
        }
        finally
        {
            _changing.Release();
        }
    }

    // A change to a standby pipeline that's standing by: no module has been made, so it's built again as the change
    // says, as a new pipeline would be. One that no longer runs as standby is built again by its host, to run.
    private PipelineChangeReport ApplyStandingBy(PipelineChange change)
    {
        var (specs, connections, options) = (change.Next.Specs, change.Next.Connections, change.Next.Options);
        var before = _layout.Modules;
        var nodes = new Node[specs.Length];
        for (var i = 0; i < specs.Length; i++)
            nodes[i] = NewNode(specs[i], options);
        Wire(nodes, specs, connections);
        Adopt(change.Next.Resources);
        Credential = PipelineCredentials.Verify(options, Gates.Store);
        Options = options;
        Gates.OptionsChanged();
        Install(nodes, specs, options, kept: null);
        if (!RunsAsStandby)
        {
            _standbyLost = true;
            Interlocked.CompareExchange(ref _stoppedBecause, "it no longer runs as standby", null);
            Stop();
        }
        return new PipelineChangeReport([.. specs.Select(s => s.Info)], [.. before], [], [], []);
    }

    private async Task<PipelineChangeReport> ApplyCoreAsync(PipelineChange change)
    {
        var (specs, connections, options) = (change.Next.Specs, change.Next.Connections, change.Next.Options);
        var plan = ChangePlan.Of(change, _nodesByModule, _nodes, SameShape, NewNode);
        foreach (var (old, replacement) in plan.Replacements)
            replacement.AdoptStates(old);
        Store?.Changed();
        var stateChange = Store is null ? null : new State.StateChange(Store, plan, Options, options);
        Adopt(change.Next.Resources);
        try
        {
            await CreateAllAsync(plan.Created).ConfigureAwait(false);
        }
        catch
        {
            stateChange?.Undo();
            throw;
        }
        var removed = _nodes.Where(node => !plan.Kept.Contains(node)).ToList();
        var askedToMerge = AsksToMerge;

        // New modules are ready before anything feeds them, then everything is connected as the change says.
        foreach (var node in plan.Created.OfType<InflectionNode>())
            _ = node.Start();
        var removedLinks = removed.ToDictionary(node => node, node => node.Links);
        Wire(plan.Nodes, specs, connections);
        foreach (var (node, links) in removedLinks)
            node.Links = Remaining(links, plan);
        Credential = PipelineCredentials.Verify(options, Gates.Store);
        Options = options;
        Gates.OptionsChanged();
        Install(plan.Nodes, specs, options, plan.Updates.Select(u => (u.Old, u.Node)));
        if (Discretion.WhyNotAll() is { } hidden)
            Notify(hidden);

        // Kept modules take their new specs, between messages.
        var keptState = await Task.WhenAll(plan.Updates.Select(u => u.Node.UpdateAsync(u.Spec, u.Reconfigure))).ConfigureAwait(false);
        var unchanged = new List<ModuleInfo>();
        var reconfigured = new List<ModuleInfo>();
        for (var i = 0; i < plan.Updates.Count; i++)
        {
            var info = plan.Updates[i].Spec.Info;
            if (!plan.Updates[i].Reconfigure)
                unchanged.Add(info);
            else if (keptState[i])
                reconfigured.Add(info);
            else
                plan.Replaced.Add(info);
        }

        foreach (var source in plan.Created.OfType<SourceNode>())
        {
            _inFlight.AddSource(); // held until the source finishes
            source.Start(StoppingToken);
        }
        await RemoveAsync(removed).ConfigureAwait(false);
        if (Store is not null)
        {
            // Written now, not at the next flush, so the files never have frames numbered by one text after a snapshot of another.
            stateChange!.Complete(removed);
            await Store.CycleAsync(_nodes, final: false).ConfigureAwait(false);
        }

        // The pipeline's credential, its #holds and its #permission lines may have changed under running sources (Q319).
        CheckSourcesAgain();
        return new PipelineChangeReport(plan.Added, [.. removed.Where(node => !plan.ReplacedOld.Contains(node)).Select(node => node.Spec.Info)], reconfigured, plan.Replaced, unchanged) { Waiting = NoteMerging(askedToMerge) };
    }

    // Says that a change to merge = on waits for a restart, as merging starts and ends with the pipeline. Null if it
    // hasn't changed, or was changed back to what the pipeline does.
    private string? NoteMerging(bool askedBefore)
    {
        if (AsksToMerge == askedBefore || AsksToMerge == RunsMerged)
            return null;
        var note = AsksToMerge
            ? "It starts merging with the group's other members when it's next started: merge = on isn't taken up while it runs."
            : "It goes on merging with the group's other members until it's stopped and started again: merge = on isn't dropped while it runs.";
        Notify(note);
        return note;
    }

    // The new modules' instances are made first, so a factory that throws leaves the pipeline as it was.
    private static async Task CreateAllAsync(List<Node> created)
    {
        try
        {
            foreach (var node in created)
                node.CreateModule();
        }
        catch
        {
            foreach (var node in created)
                await node.DisposeModuleAsync().ConfigureAwait(false);
            throw;
        }
    }

    // A removed module's links to the modules that are still there, so what it has finishes where it was going.
    private static Fanout Remaining(Fanout links, ChangePlan plan)
    {
        var still = Enumerable.Range(0, links.Targets.Length).Where(i => !plan.Kept.Contains(links.Targets[i]) || plan.Nodes.Contains(links.Targets[i])).ToList();
        return new Fanout([.. still.Select(i => links.Targets[i])], [.. still.Select(i => links.Inputs[i])], [.. still.Select(i => links.Counts[i])]);
    }

    // Whether a kept module can carry on in place: the same inflections, and the same buffer.
    private bool SameShape(Node old, NodeSpec spec, PipelineOptions options)
    {
        if (!old.Spec.Inflections.Select(i => i.Info.Inflection).SequenceEqual(spec.Inflections.Select(i => i.Info.Inflection)))
            return false;
        return old is not InflectionNode inflection
            || (inflection.Capacity == (spec.Options.BufferSize ?? options.BufferSize) && inflection.Lossless == spec.Options.Lossless);
    }

    // Takes modules out: sources first, then the rest, each after the removed modules that feed it, so what's in
    // their buffers can finish on its way.
    private static async Task RemoveAsync(List<Node> removed)
    {
        await Task.WhenAll(removed.OfType<SourceNode>().Select(source => source.RemoveAsync())).ConfigureAwait(false);
        var waiting = removed.OfType<InflectionNode>().ToHashSet();
        while (waiting.Count > 0)
        {
            var ready = waiting.Where(node => !waiting.Any(other => other != node && other.Downstream.Contains(node))).ToList();
            if (ready.Count == 0)
                ready = [.. waiting]; // they feed each other round in a loop
            await Task.WhenAll(ready.Select(node => node.RemoveAsync())).ConfigureAwait(false);
            waiting.ExceptWith(ready);
        }
    }

    private Node NodeOf(ModuleInfo module)
    {
        ArgumentNullException.ThrowIfNull(module);
        return _nodesByModule.TryGetValue(module, out var node)
            ? node
            : throw new ArgumentException($"{module} isn't part of this pipeline.", nameof(module));
    }

    /// <summary>
    /// Runs the pipeline until it halts: every source has finished and every message has left the pipeline.
    /// </summary>
    /// <param name="cancellationToken">
    /// Asks the pipeline to stop, as <see cref="Stop"/> does. Sources stop, and messages already in the pipeline
    /// get <see cref="PipelineOptions.DrainTimeout"/> to finish.
    /// </param>
    /// <exception cref="InvalidOperationException">The pipeline has already run, or a module couldn't be created.</exception>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _state, Running, NotStarted) != NotStarted)
            throw new InvalidOperationException("A pipeline can only run once. Build a new one to run it again.");
        return RunCoreAsync(cancellationToken);
    }

    /// <summary>
    /// Asks the pipeline to stop: sources are cancelled, and messages already in the pipeline get
    /// <see cref="PipelineOptions.DrainTimeout"/> to finish before modules are cancelled and the rest abandoned. Messages
    /// modules keep whose leases a source may be waiting for, such as a request to a Listen in a part-filled batch, are
    /// let out, or let go, as soon as nothing else is left.
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0 || Volatile.Read(ref _state) == Finished)
            return;
        try
        {
            _stopSources.Cancel();
            _abort.CancelAfter(Options.DrainTimeout);
        }
        catch (ObjectDisposedException)
        {
            // The pipeline finished in the meantime.
        }

        // With nothing else in flight, nothing would be released to notice that sources wait for what modules keep. Not
        // on this thread, which may be a signal's or a timer's, since a module's flush runs its own code.
        if (_inFlight.OnlySources)
            _ = Task.Run(LetSourcesFinish);
    }

    /// <summary>Stops the pipeline without waiting for messages to finish, and disposes its modules.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _state, Finished, NotStarted) == NotStarted)
        {
            _abort.Dispose();
            _stopSources.Dispose();
            DisposeResources();
            return;
        }

        if (!_finished.Task.IsCompleted)
        {
            Stop();
            try
            {
                _abort.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pipeline finished in the meantime.
            }
        }
        await _finished.Task.ConfigureAwait(false);
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        Meep2.Security.TrustStoreSource? trust = null;
        StandbyLease? lease = null;
        MergeMembership? merge = null;
        CancellationTokenRegistration lost = default;
        try
        {
            // A standby pipeline waits until this daemon is to run it, following its state meanwhile (standby.md).
            if (RunsAsStandby)
            {
                _standingBy = true;
                try
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, StoppingToken);
                    lease = await Options.StandbyGroup!.ActiveAsync(Name, Options.State!, waiting.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // asked to stop while standing by
                }
                finally
                {
                    // Under the change lock, so a change made while standing by is all in before modules are made.
                    await _changing.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    _standingBy = false;
                    _changing.Release();
                }
                if (Volatile.Read(ref _stopping) != 0)
                {
                    lease.Dispose();
                    lease = null;
                    return; // stopped as it was handed the lease
                }
                Notify(lease.Term is { } term ? $"Running here, as this daemon leads its group in term {term}." : "Running here: this daemon is in no group, so nothing stands by for it.");
            }

            // The state store is opened first, so modules find what was saved as they start (state-store.md). A dry
            // run saves nothing.
            if (Options.State is { } state && Options.Dry == DryRun.Off)
                Store = State.PipelineStore.Open(this, state, lease?.Term);
            if (lease is not null && Store is not null)
            {
                lease.Serve(Store.Feed);
                if (lease.Term is not null && Options.StandbyGrace > TimeSpan.Zero)
                    Store.QuietUntil = Options.Time.GetUtcNow().UtcDateTime + Options.StandbyGrace;
                lost = lease.Lost.Register(static state =>
                {
                    var (pipeline, lease) = ((Pipeline, StandbyLease))state!;
                    pipeline._standbyLost = true;
                    var why = lease.LostBecause ?? "this daemon no longer leads its group";
                    if (Interlocked.CompareExchange(ref pipeline._stoppedBecause, why, null) is null)
                        pipeline.Notify($"Stopping, to stand by: {why}.");
                    // Standby closes the feed itself, unless it's handing over, when followers get the last frames.
                    pipeline.Stop();
                }, (this, lease));
            }
            if (Store is not null && Options is { Merge: true } && !RunsAsStandby)
            {
                if (AsksToMerge)
                {
                    merge = Options.MergeGroup!.Join(new MergedPipeline(this, Store));
                    Store.Merge = merge;
                    if (Options.StandbyGrace > TimeSpan.Zero)
                        Store.QuietUntil = Options.Time.GetUtcNow().UtcDateTime + Options.StandbyGrace;
                }
                else
                {
                    Notify("Merges with nothing: this daemon has no group to merge it with, so it runs as it would alone.");
                }
            }
            if (Discretion.WhyNotAll() is { } hidden)
                Notify(hidden);
            foreach (var node in _nodes)
                node.CreateModule();
            s_running.TryAdd(this, 0);
            Metrics.Publish();

            // The pipeline's traces start with its own sources, not inside the span of whatever started it, such as
            // the Host module. The modules' tasks, started below, inherit this.
            System.Diagnostics.Activity.Current = null;

            // A store that changes, as by a revocation or a narrower definition, may take away what a running source
            // started with (Q319).
            trust = Options.Trust;
            if (trust is not null)
                trust.Changed += CheckSourcesAgain;

            // Held while starting up, so the pipeline can't halt before every source is running, nor be quiet before
            // every source has started (WhenQuietAsync).
            _inFlight.Add();
            Busy();
            foreach (var node in _inflections)
                _ = node.Start();
            foreach (var source in _sources)
            {
                _inFlight.AddSource(); // held until the source finishes
                source.Start(StoppingToken);
            }
            Store?.Start();
            NotBusy();

            using (_abort.Token.Register(static state => ((Pipeline)state!).Abort(), this))
            using (cancellationToken.Register(static state => ((Pipeline)state!).Stop(), this))
            {
                ReleaseHold();
                await _halted.Task.ConfigureAwait(false);
            }

            // A change being applied as the pipeline halted finishes first.
            await _changing.WaitAsync().ConfigureAwait(false);
            _changing.Release();
            await Task.WhenAll(_inflections.Select(node => node.Loop)).ConfigureAwait(false);
        }
        finally
        {
            await lost.DisposeAsync().ConfigureAwait(false);
            if (trust is not null)
                trust.Changed -= CheckSourcesAgain;
            Volatile.Write(ref _state, Finished);
            s_running.TryRemove(this, out _);
            foreach (var node in _nodes)
                node.Taps.CloseAll();
            merge?.Dispose();
            if (Store is { } store)
            {
                // A last snapshot, so a restart reads one file (Q499).
                store.StopFlushing();
                await store.CycleAsync(_nodes, final: true).ConfigureAwait(false);
                await store.DisposeAsync().ConfigureAwait(false);
            }
            lease?.Dispose();
            foreach (var node in _nodes)
                await node.DisposeModuleAsync().ConfigureAwait(false);
            _abort.Dispose();
            _stopSources.Dispose(); // its token, kept as StoppingToken, still reads as it was (M7)
            DisposeResources();
            _finished.TrySetResult();
        }
    }

    // What the modules use that the pipeline disposes of when it finishes (PipelineBuilder.Owns), held weakly, so one a
    // live change leaves unused can be collected, and its finalizer close it, before the pipeline finishes.
    private readonly List<WeakReference<IDisposable>> _resources = [];

    private void Adopt(IDisposable[] resources)
    {
        lock (_resources)
        {
            _resources.RemoveAll(weak => !weak.TryGetTarget(out _));
            _resources.AddRange(resources.Select(resource => new WeakReference<IDisposable>(resource)));
        }
    }

    private void DisposeResources()
    {
        List<WeakReference<IDisposable>> resources;
        lock (_resources)
        {
            resources = [.. _resources];
            _resources.Clear();
        }
        foreach (var weak in resources)
        {
            if (!weak.TryGetTarget(out var resource))
                continue;
            try
            {
                resource.Dispose();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Notify($"{Name} couldn't dispose of something its modules used: {exception.Message}");
            }
        }
    }

    // Checks each running source again against the pipeline's own credential, as it is now (Q319).
    private void CheckSourcesAgain()
    {
        if (Volatile.Read(ref _state) != Running)
            return;
        foreach (var source in _sources)
            source.CheckAgain();
    }

    // Gives up waiting: cancels modules, and abandons sources and messages that haven't finished.
    private void Abort()
    {
        if (Volatile.Read(ref _state) != Running)
            return;
        _aborting = true;
        _stopSources.Cancel();
        foreach (var source in _sources)
            source.Abandon();
        foreach (var node in _inflections)
        {
            node.AbandonKept();
            node.Complete();
        }
    }

    private void OnHalted()
    {
        foreach (var node in _inflections)
            node.Complete();
        _halted.TrySetResult();
    }

    /// <summary>Stamps a message as emitted by <paramref name="from"/> and sends it downstream.</summary>
    /// <param name="emitter">The module, or its inflection, that the message records as emitting it.</param>
    /// <param name="defaultParent">The parent for a new message that doesn't name its own.</param>
    internal void Emit(Node from, ModuleInfo emitter, Message message, Message? defaultParent) =>
        StampAndDeliver(from, emitter, message, defaultParent, scope: null);

    /// <summary>
    /// Emits a message made from messages that have finished (<see cref="ModuleContext.EmitLater"/>): it descends from
    /// them, but inherits neither their tracking (leases, outcomes) nor their deadlines.
    /// </summary>
    internal void EmitLater(Node from, ModuleInfo emitter, Message message, Message? defaultParent) =>
        StampAndDeliver(from, emitter, message, defaultParent, scope: null, Inheritance.LineageOnly);

    /// <summary>Emits a new message carrying a lease, which stays open while the message or its descendants are in flight.</summary>
    /// <param name="holdUntilDone">
    /// Where a module that handles messages keeps the leases it made, so it holds them until it has finished handling
    /// its message (Q123). A source, which runs for as long as it likes, lets go of its hold at the lease's first emit.
    /// </param>
    internal void EmitLeased(Node from, ModuleInfo emitter, Message message, Lease lease, Message? defaultParent, List<Lease>? holdUntilDone = null)
    {
        if (message.IsStamped)
            throw new ArgumentException("Only a new message can carry a lease, not one that has been emitted before.", nameof(message));

        if (!lease.IsAttached)
        {
            // A failure while the lease closes is reported as coming from the module that first emitted it.
            var maker = from.Info;
            lease.Attach((closing, exception) => ReportFault(maker, $"Couldn't close lease {closing.Number}", exception));
        }
        StampAndDeliver(from, emitter, message, defaultParent, lease.Scope);

        // The module that made the lease held it until now, so it couldn't close before it was emitted. One that
        // handles messages keeps holding it until it has finished with the message it's on.
        if (lease.TakeMakersHold())
        {
            if (holdUntilDone is not null)
                holdUntilDone.Add(lease);
            else
                lease.Scope.Release();
        }
    }

    /// <summary>Emits a new message, and reports when it and every message made from it have finished.</summary>
    internal Task<MessageOutcome> EmitTracked(Node from, ModuleInfo emitter, Message message, Message? defaultParent, Inheritance inheritance = Inheritance.All)
    {
        if (message.IsStamped)
            throw new ArgumentException("Only a new message can be tracked, not one that has been emitted before.", nameof(message));

        var outcome = new OutcomeScope();
        StampAndDeliver(from, emitter, message, defaultParent, outcome, inheritance);

        // Any new error was settled first, so an error that went nowhere is counted in the outcome.
        outcome.Release();
        return outcome.Task;
    }

    // Stamps, counts, traces and taps a message, then sends it downstream. A scope given here (a lease's, or a tracked
    // emit's outcome) is added to what the message inherits from its parents. Scopes made for a new error are released
    // once delivery is done.
    private void StampAndDeliver(Node from, ModuleInfo emitter, Message message, Message? defaultParent, TrackingScope? scope, Inheritance inheritance = Inheritance.All)
    {
        List<TrackingScope>? created = null;
        Stamper.Stamp(message, new Stamping(emitter, from, defaultParent, this, inheritance), ref created);
        if (scope is not null)
            message.Tracking = message.Tracking.Append(scope);

        // What's made from it is gathered back further down, which needs to know when none is left (gather.md).
        OriginScope? origin = null;
        if (from.Options.Gathered && message is not ErrorMessage)
        {
            origin = new OriginScope(message);
            message.Tracking = message.Tracking.Append(origin);
        }
        from.Counters.Emitted();
        if (from is SourceNode && message is not ErrorMessage)
            _sourceWindow?.Add(message.Id);
        if (Tracing.IsOn)
            Tracing.Emitted(from, emitter, message);
        from.Taps.Offer(message);
        Deliver(from, message);
        TrackingScope.ReleaseAll(created);
        origin?.Release(); // the hold its maker had until the first delivery was done
    }

    /// <summary>Sends a message to each module <paramref name="from"/> feeds, or past one when it doesn't take it.</summary>
    internal void Deliver(Node from, Message message)
    {
        var links = from.Links;
        for (var i = 0; i < links.Targets.Length; i++)
            DeliverTo(links.Targets[i], message, depth: 0, links.Inputs[i], links.Counts[i]);
    }

    // Sends a message along one link, counting it on the link unless it stops at the module at its end because that
    // module has @errors and it isn't one. An error that passes a module with @no-errors is counted (Q179).
    private void DeliverTo(InflectionNode target, Message message, int depth, int input, LinkCount link)
    {
        if (depth > MaxForwardDepth)
        {
            target.Counters.Filtered();
            return;
        }
        var isError = message is ErrorMessage;
        var wanted = target.Options.Errors switch
        {
            ErrorDelivery.Only => isError,
            ErrorDelivery.Exclude => !isError,
            _ => true,
        };
        if (wanted || isError || target.Options.Bypass)
            link.Count(isError);

        if (target.IsStopped)
        {
            // The error policy stopped this module's branch. An error dropped here is reported as unhandled.
            target.Counters.Dropped();
            message.Tracking.Flag(MessageOutcome.Dropped);
            return;
        }
        if (target.Router is { } router)
        {
            if (target.IsGated && Refused(target, message, depth))
                return;
            // Distribute: the message goes on down one copy of the branch below, chosen here, on this thread.
            target.Counters.Received();
            target.Counters.Passed();
            target.Taps.Offer(message);
            Route(target, router, message, depth);
            return;
        }

        if (wanted && target.Accepts(message))
        {
            if (!target.Handles(message))
            {
                // The module could take it, but the pipeline says its expressions don't fit this type: skip it.
                Forward(target, message, depth);
            }
            else if (target.HasExpiredFor(message))
            {
                // Expired messages stop at the next module that would take them (Q12).
                target.Counters.Expired();
                message.Tracking.Flag(MessageOutcome.Expired);
            }
            else if (target.IsGated && Refused(target, message, depth))
            {
                // It lacked a permission the module needs: it became a PermissionDenied error, or an error passed by.
            }
            else
            {
                // A Confirm below waits for this module to finish with it, though it goes on now (Q685). The receipt
                // goes on the message before the module can take it from its buffer.
                if (target.IsPassthrough && target.Options.Receipted && message is not ErrorMessage)
                    SendReceipt.Add(message, new SendReceipt(target.Info, target));
                target.Enqueue(message, input);
                if (target.IsPassthrough)
                {
                    target.Counters.Passed();
                    target.Taps.Offer(message);
                    Forward(target, message, depth);
                }
            }
        }
        else if (isError || target.Options.Bypass)
        {
            // Errors always look further downstream for a module that takes them; other messages only with bypass.
            Forward(target, message, depth);
        }
        else if (!wanted)
        {
            target.Counters.Filtered();
        }
        else
        {
            // None of the module's inflections takes this type: that's an error, not a silent drop (Q54).
            target.Counters.Refused();
            var error = new ErrorMessage { Error = $"{target.Info} doesn't take {message.GetType().Name} messages." };
            Emit(target, target.Info, error, defaultParent: message);
        }
    }

    // Whether a gated module refuses a message, before it's delivered, so a passthrough or Distribute doesn't pass it on
    // either. A refused message becomes a PermissionDenied error from the module, following the error policy (Q258).
    // A refused error passes the module by, as one it doesn't take would, so it still finds whatever handles errors and
    // refusals don't pile up on each other.
    private bool Refused(InflectionNode target, Message message, int depth)
    {
        if (target.GateFor(message) is not { } gate || gate.Check(message) is not { } refusal)
            return false;
        // It reached the module, so it's received too, as one the module's own check refuses is.
        target.Counters.Received();
        target.Counters.Denied();
        var denial = message is ErrorMessage ? null : new PermissionDenied(target.Info, refusal.Needed, refusal.Reasons);
        if (Tracing.IsOn)
            Tracing.Denied(target, target.Info, message, refusal, denial);
        if (denial is null)
            Forward(target, message, depth);
        else
            Emit(target, target.Info, denial, defaultParent: message);
        return true;
    }

    /// <summary>
    /// Sends an error on past a module that took it from its buffer but may not let it out, so it still finds whatever
    /// handles errors, as one a gate refuses does (sensitivity.md, Q960). A passthrough has passed it on already.
    /// </summary>
    internal void PassBy(InflectionNode module, ErrorMessage error)
    {
        if (!module.IsPassthrough)
            Forward(module, error, depth: 0);
    }

    private void Forward(InflectionNode from, Message message, int depth)
    {
        var links = from.Links;
        for (var i = 0; i < links.Targets.Length; i++)
            DeliverTo(links.Targets[i], message, depth + 1, links.Inputs[i], links.Counts[i]);
    }

    // The copies a router feeds are its downstream modules in order, each copy's in a run: copy n is the n-th run.
    private void Route(InflectionNode from, IRouteMessages router, Message message, int depth)
    {
        var links = from.Links;
        var lanes = router.Lanes;
        if (lanes < 1 || links.Targets.Length % lanes != 0)
        {
            Forward(from, message, depth);
            return;
        }
        int lane;
        try
        {
            lane = router.LaneOf(message);
            if ((uint)lane >= (uint)lanes)
                lane = (int)((uint)lane % (uint)lanes);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // By its id, so the message takes the same copy in every process, as it would without a key.
            lane = StableHash.Bucket(StableHash.Of(message.Id), lanes);
        }
        var size = links.Targets.Length / lanes;
        for (var i = lane * size; i < (lane + 1) * size; i++)
            DeliverTo(links.Targets[i], message, depth + 1, links.Inputs[i], links.Counts[i]);
    }

    /// <summary>Keeps a message a module has finished handling, with its leases open (<see cref="ModuleContext.Keep"/>).</summary>
    internal void Keep(Message message)
    {
        message.Tracking.AddRef();
        Interlocked.Increment(ref _kept);
    }

    /// <summary>Stops keeping a message, which finishes unless something made from it is still in flight.</summary>
    internal void LetGo(Message message, MessageOutcome outcome)
    {
        message.Tracking.Release(outcome);
        Interlocked.Decrement(ref _kept);
    }

    /// <summary>Holds the pipeline open, unless it has halted. Returns whether it did; release with <see cref="ReleaseHold"/>.</summary>
    internal bool TryHold() => _inFlight.TryAdd();

    /// <summary>Counts a message into a buffer or handler.</summary>
    internal void AddRef(Message message)
    {
        _inFlight.Add();
        Busy();
        message.Tracking.AddRef();
    }

    /// <summary>Counts a message out of a buffer or handler.</summary>
    internal void Release(Message message, MessageOutcome outcome)
    {
        message.Tracking.Release(outcome);
        NotBusy();
        ReleaseHold();
    }

    /// <summary>Counts work the pipeline is doing now: a message in a buffer or handler, or a module's flush.</summary>
    internal void Busy() => Interlocked.Increment(ref _busy);

    /// <summary>Counts that work done, and wakes whoever waits for the pipeline to be quiet when none is left.</summary>
    internal void NotBusy()
    {
        if (Interlocked.Decrement(ref _busy) == 0)
            Volatile.Read(ref _quiet)?.TrySetResult();
    }

    /// <summary>
    /// Completes once no message is in a buffer or handler and no module is flushing: for a replay, which moves the
    /// pipeline's clock on only once what happened before has been dealt with (Q433). Messages a module keeps, as a
    /// batch does, don't count. Work a timer starts is seen once it reaches the pipeline, so it waits a moment and
    /// looks again before it says the pipeline is quiet.
    /// </summary>
    public async Task WhenQuietAsync(CancellationToken cancellationToken = default)
    {
        var calm = 0;
        while (calm < 2)
        {
            if (Volatile.Read(ref _busy) <= 0)
            {
                calm++;
                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                continue;
            }
            calm = 0;
            var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _quiet, quiet);
            if (Volatile.Read(ref _busy) > 0)
                await quiet.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases one count, such as a source's or the startup hold, and halts at zero. Before halting, modules that keep
    /// messages are flushed, so a part-filled batch still goes out, and flushed again if that brings them more to keep;
    /// what they still keep after that is let go.
    /// </summary>
    internal void ReleaseHold() => Released(_inFlight.Release());

    /// <summary>Releases a source's count, as it finishes, or a live change's, and halts at zero, as <see cref="ReleaseHold"/> does.</summary>
    internal void ReleaseSource() => Released(_inFlight.ReleaseSource());

    private void Released(bool nothingLeft)
    {
        if (!nothingLeft)
        {
            // The token, not _stopping, which is set just before it: modules look at the token in their last flush.
            if (StoppingToken.IsCancellationRequested && _inFlight.OnlySources)
                LetSourcesFinish();
            return;
        }
        if (Volatile.Read(ref _kept) > 0 && FlushKept())
            return;
        if (!_inFlight.TryHalt())
            return; // something started meanwhile
        foreach (var node in _inflections)
            node.AbandonKept();
        OnHalted();
    }

    // While stopping, with nothing left but sources that haven't finished: one may be waiting for the leases of messages
    // that modules keep, as a Listen waits until its requests are answered, and those modules wait for the sources to
    // finish before their last flush. So they're flushed now, and leases they still keep after that are let go. What
    // carries no lease holds no source up, so it's left for the usual last flush. A message that a source still emits
    // after this, and a module keeps, brings the pipeline here again.
    private void LetSourcesFinish()
    {
        if (Volatile.Read(ref _kept) == 0 || !_inflections.Any(node => node.KeepsLeased) || FlushKept())
            return;
        foreach (var node in _inflections)
            node.AbandonLeased();
    }

    // Flushes modules that keep messages they haven't had a last chance to emit, holding the pipeline open until each
    // has. False if there are none. Those below another wait for the next time nothing is left to do, so they have what
    // it lets out before they're flushed: a Zip can pair it, and a batch take it in. In a loop, where each is below the
    // other, all are flushed. It ends, as a module isn't flushed again for what it kept before, or let out itself.
    private bool FlushKept()
    {
        var waiting = _inflections.Where(node => node.NeedsLastFlush).ToList();
        if (waiting.Count == 0)
            return false;
        if (!_inFlight.TryAdd())
            return true; // it halted meanwhile
        var below = InflectionNode.Below(waiting);
        var first = waiting.Where(node => !below.Contains(node)).ToList();
        foreach (var node in first.Count > 0 ? first : waiting)
        {
            if (!node.TakeLastFlush())
                continue; // another thread, which also saw nothing left to do, is flushing it
            _inFlight.Add();
            _ = node.FlushAsync(finishing: true).ContinueWith(_ => ReleaseHold(), TaskScheduler.Default);
        }
        ReleaseHold();
        return true;
    }

    /// <summary>
    /// Deals with an error that nothing handled, following the error policy of the module that emitted it: logs it
    /// unless the policy ignores it, and counts it towards stopping the pipeline. An error a module answered, such as
    /// a Send replying to a request, is logged but not counted (Q100).
    /// </summary>
    internal void ReportUnhandled(ErrorMessage error)
    {
        var answered = error.AnsweredBy is not null;
        if (!answered)
            error.Tracking.Flag(MessageOutcome.UnhandledError);
        var policy = error.EmittedBy is { } emitter && _nodesByModule.TryGetValue(emitter, out var node)
            ? node.Policy
            : Options.ErrorPolicy;
        if (!policy.LogUnhandled)
            return;
        try
        {
            Options.UnhandledError?.Invoke(error);
            if (Options.LogError is { } log)
                log(Discretion.Line(error));
            else if (Options.UnhandledError is null)
                Console.Error.WriteLine((answered ? "" : "unhandled ") + Discretion.Line(error));
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"The pipeline's unhandled-error callback failed: {exception}");
        }
        // A refusal is a gate doing its job, not a fault, so a stream of unwelcome requests can't stop the pipeline.
        if (!answered && error is not (PermissionDenied or NotCleared))
            CountTowardsStopping(error);
    }

    /// <summary>Passes a notice about the pipeline itself to the notice callback.</summary>
    internal void Notify(string notice)
    {
        try
        {
            (Options.Notice ?? WriteNoticeToStandardError)(notice);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"The pipeline's notice callback failed: {exception}");
        }
    }

    // stop-pipeline at N%: marks the source messages an unhandled error came from, and stops the pipeline once too
    // many of the recent ones have failed.
    private void CountTowardsStopping(ErrorMessage error)
    {
        if (_sourceWindow is null || Options.ErrorPolicy.StopPipelineAtPercent is not { } percent)
            return;
        var (failed, count) = (0, 0);
        foreach (var source in SourceMessagesBehind(error))
            (failed, count) = _sourceWindow.MarkFailed(source.Id);
        if (count >= ErrorPolicy.StopPipelineMinimum && failed * 100.0 >= percent * count)
        {
            StopForPolicy(
                $"{failed} of the last {count} messages from its sources ended in errors nothing handled, " +
                $"which reaches its limit of {percent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}%");
        }
    }

    // The messages from sources that a message was made from, found by walking up its ancestors.
    private IEnumerable<Message> SourceMessagesBehind(Message message)
    {
        var seen = new HashSet<Message>(ReferenceEqualityComparer.Instance);
        var waiting = new Queue<Message>();
        waiting.Enqueue(message);
        while (waiting.TryDequeue(out var current))
        {
            if (!seen.Add(current))
                continue;
            if (current is not ErrorMessage && current.EmittedBy is { } emitter && _sourceInfos.Contains(emitter))
            {
                yield return current;
                continue;
            }
            foreach (var parent in current.Parents)
                waiting.Enqueue(parent);
        }
    }

    /// <summary>Stops the pipeline because of its error policy, recording why.</summary>
    internal void StopForPolicy(string reason)
    {
        if (Interlocked.CompareExchange(ref _stoppedBecause, reason, null) is not null)
            return;
        Notify($"Stopping the pipeline, because {reason}.");
        Stop();
    }

    /// <summary>Reports a problem with a module itself, rather than with a message.</summary>
    internal void ReportFault(ModuleInfo module, string problem, Exception exception)
    {
        var error = new ErrorMessage
        {
            Error = $"{problem}: {exception.Message}",
            Exception = exception,
            Sensitivity = _nodesByModule.TryGetValue(module, out var node) ? node.MayQuote : module.Sensitivity,
        };
        error.EmittedBy = module;
        ReportUnhandled(error);
    }

    private static void WriteNoticeToStandardError(string notice) => Console.Error.WriteLine(notice);
}

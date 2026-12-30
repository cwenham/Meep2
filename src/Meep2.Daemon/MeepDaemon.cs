using Meep2.SDK.Modules;
using System.Collections.Concurrent;
using Meep2.Daemon.Raft;
using Meep2.Daemon.Subscriptions;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.Security;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// Runs pipelines in the background and answers a control API on a local socket (goal 8, Q40, Q63, Q64): the
/// <c>meep daemon</c> command, and anything else that wants to host pipelines this way.
/// </summary>
/// <remarks>
/// <para>
/// The API is HTTP with JSON, on a Unix domain socket in <c>~/.meep/daemon</c>, a folder only you can open, and with
/// the settings' <c>listen</c>, at an https:// address for other machines, perhaps needing a client certificate from
/// a root in the trust store (mutual TLS). On the socket, the daemon asks the system which user connected, and lets
/// the one running it do everything without a credential. Every other client presents a credential with each
/// request and signs the request with its key (<see cref="DaemonAccess"/>, <c>docs/clients.md</c>), and the
/// <c>meep.daemon.observe</c>, <c>.inject</c> and <c>.control</c> permissions it holds say what it may do. An SSH
/// tunnel to the socket still arrives as your own user.
/// </para>
/// <para>The API, with the permission each part needs (observe, inject or control, under <c>meep.daemon.</c>):</para>
/// <list type="bullet">
/// <item><c>GET /</c>: the daemon and what you may do.</item>
/// <item><c>GET /verbs?pipeline=…</c>: the verbs its build has, or a pipeline's, plugins included (observe).</item>
/// <item><c>GET /marks/effects</c>: reads the marks on databases and files again (<c>meep mark</c>), and says what they'd stop
/// running pipelines from doing (observe).</item>
/// <item><c>GET /listener</c>: where it takes clients from other machines, and the certificate it shows them (observe).</item>
/// <item>
/// <c>GET /pipelines</c>, <c>GET /pipelines/{name}</c>: what's running, each module's counts, and how many messages
/// each link of its graph has carried, by the link's key (observe). See <see cref="PipelineDetail"/>.
/// </item>
/// <item>
/// <c>GET /pipelines/{name}/stats?every=1s</c>: those counts as a live stream of server-sent events (observe). A
/// <c>graph</c> event comes between them, straight away, when the pipeline's graph changes.
/// </item>
/// <item>
/// <c>GET /pipelines/{name}/graph</c>: its modules, where each is written, its verb's role, and the links between
/// them with the message types they carry (observe). See <see cref="PipelineGraph"/>.
/// </item>
/// <item><c>GET /pipelines/{name}/modules/{module}/tap?where=…&amp;sample=…&amp;reveal=…</c>: the messages passing a module, as a live stream (observe).</item>
/// <item><c>POST /pipelines/{name}/modules/{module}/inject</c>: sends text, or JSON, into a module (inject).</item>
/// <item><c>POST /pipelines</c>, <c>DELETE /pipelines/{name}</c>, <c>POST /stop</c>: start and stop pipelines, and the daemon (control).</item>
/// <item><c>GET /ws</c>: a WebSocket that carries all of the above, both ways, over one connection (Q108). See <see cref="SocketSession"/>.</item>
/// <item>
/// <c>POST /subscribe</c>, over <c>/ws</c> only: the pipelines, their counts, handling times, bytes and the host's
/// runtime, each at a rate of its own, sending only what changed, changed as it goes (observe). See
/// <see cref="Subscription"/>.
/// </item>
/// </list>
/// <para>
/// A pipeline that ends on its own stays listed for as long as its file's <c>keep-finished</c> says, 24 hours unless
/// it says otherwise, with its final counts and why it stopped (Q111). One that someone stops leaves the list.
/// </para>
/// </remarks>
public sealed class MeepDaemon : IAsyncDisposable, ISubscriptionHost
{
    private readonly Lazy<RuntimeMetrics> _runtime = new(() => new RuntimeMetrics());
    private readonly Lock _signalling = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HostInfo? _identity;
    private IDisposable? _meepHosts;
    private IDisposable? _inboxes;
    private RaftHost? _raft;
    private DaemonMachines? _machines;
    private Standby.StandbyHost? _standby;
    private Merge.MergeHost? _merge;
    private Task _pruning = Task.CompletedTask;

    private readonly DaemonOptions _options;
    private readonly TrustStoreSource _trust;
    private readonly MarksSource _marks;
    private readonly ConcurrentDictionary<string, HostedPipeline> _pipelines = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _logging = new();

    // The vault, opened on the first read by any pipeline and shared by all of them, so the master key is held once
    // and zeroed when the daemon stops.
    private readonly Meep2.Secrets.SecretStoreProvider _secrets;
    private ControlSocket? _control;
    private volatile bool _opened;
    private int _stopped;
    private Task? _stop;

    /// <summary>Who may do what through the API, by their credentials.</summary>
    internal DaemonAccess Access { get; }

    /// <summary>Makes a daemon. Start it with <see cref="StartAsync"/> or <see cref="RunAsync"/>.</summary>
    public MeepDaemon(DaemonOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _trust = TrustStoreSource.Watching(TrustFolder.In(options.Plugins.Home), Log);
        _marks = MarksSource.In(options.Plugins.Home, Log);
        _secrets = new Meep2.Secrets.SecretStoreProvider(Meep2.Secrets.SecretStoreOptions.ForDaemon(options.Plugins.Home));
        Access = new DaemonAccess(new ClientGate(_trust, options.MeepNames), Log);
    }

    /// <summary>This daemon's member of its Raft group (raft.md).</summary>
    internal RaftHost Raft => _raft ?? throw new DaemonException(503, "The daemon hasn't started yet.");

    /// <summary>Its machines, for <c>Change</c> and <c>Check</c>.</summary>
    internal DaemonMachines Machines => _machines ?? throw new DaemonException(503, "The daemon hasn't started yet.");

    internal Standby.StandbyHost StandbyHost => _standby ?? throw new DaemonException(503, "The daemon hasn't started yet.");

    internal Merge.MergeHost MergeHost => _merge ?? throw new DaemonException(503, "The daemon hasn't started yet.");

    // The fingerprint of this daemon's peer identity's key, which other members know it by (Q513), or null if it has none.
    private string? PeerKey()
    {
        try
        {
            return Meep2.SDK.Security.Credential.Parse(File.ReadAllText(TrustFolder.In(_options.Plugins.Home).PeerCredential).Trim()).KeyFingerprint;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The control socket's path.</summary>
    public string SocketPath => _options.Socket;

    /// <summary>The pipelines running now, and those that ended recently.</summary>
    public IReadOnlyCollection<HostedPipeline> Pipelines
    {
        get
        {
            Prune();
            return [.. _pipelines.Values];
        }
    }

    /// <summary>How many pipelines are listed now, without taking off those that have stayed long enough, for tests.</summary>
    internal int ListedNow => _pipelines.Count;

    /// <summary>The names of the pipelines listed now.</summary>
    internal ICollection<string> Names => _pipelines.Keys;

    /// <summary>The pipelines listed now, without pruning.</summary>
    internal ICollection<HostedPipeline> Hosted => _pipelines.Values;

    /// <summary>Completes when someone asks the daemon to stop, through the API.</summary>
    public Task StopRequested => _stopRequested.Task;

    /// <summary>Which build of Meep the daemon is.</summary>
    internal static MeepBuild Build { get; } = MeepBuild.Of(typeof(MeepDaemon).Assembly);

    /// <summary>The daemon's lasting ID, kept in <c>daemon/id</c> in Meep's folder (<see cref="HostIdentity"/>).</summary>
    public string Id => ((ISubscriptionHost)this).Identity.Id;

    HostInfo ISubscriptionHost.Identity =>
        _identity ??= new HostInfo(HostIdentity.IdOf(_options.Plugins.Home), [Environment.MachineName], MachineAddresses.Addresses(), Build, Environment.ProcessId);

    /// <summary>Where it takes clients from other machines, and the certificate it shows them.</summary>
    internal ListenerInfo Listener => ListenerReport.Of(_options, _control?.Remote, ((ISubscriptionHost)this).Identity);

    IReadOnlyCollection<HostedPipeline> ISubscriptionHost.Listed => Pipelines;

    RuntimeMetrics ISubscriptionHost.Runtime => _runtime.Value;

    Task ISubscriptionHost.Changed
    {
        get
        {
            lock (_signalling)
                return _changed.Task;
        }
    }

    // A pipeline's graph or state changed: subscriptions look again straight away.
    private void Signal()
    {
        TaskCompletionSource changed;
        lock (_signalling)
        {
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Opens the control socket.</summary>
    /// <exception cref="DaemonException">Another daemon is using the socket, or its path is too long.</exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var socket = Path.GetFullPath(SocketPath);
        var group = _options.SocketGroup is { } shared ? SocketSharing.GroupOf(shared) : (uint?)null;
        ControlSocket.Prepare(socket);
        _identity = new HostInfo(HostIdentity.IdOf(_options.Plugins.Home), await MachineAddresses.NamesAsync(cancellationToken).ConfigureAwait(false), MachineAddresses.Addresses(), Build, Environment.ProcessId);
        // Meep hosts the settings name, and those learned before, get origins from the first request (Q213).
        Meep2.Modules.MeepHosts.Configure(_options.MeepHosts);
        // Set, never cleared: it's for the whole process, as meep run's option is, and a daemon without it in the same
        // process (as in tests) shouldn't undo it.
        if (_options.MeepHostPublic)
            Meep2.Modules.MeepHosts.AnswerAnyone = true;
        _meepHosts = Meep2.Modules.MeepHosts.Keep(_options.MeepHostsFile);

        // With a listen address, its pipelines' Listen "meep:///Inbox" take other daemons' messages there.
        if (_options.Remote is { } listening)
            _inboxes = Meep2.Modules.MeepInboxes.Host(_identity.Id, new Uri(listening.Url).Authority);
        // Its Raft group, if it's in one; with a listen address, other members reach it at its @raft inbox (raft.md).
        _raft = new RaftHost(new RaftHostOptions(_options.RaftFolder, _identity.Id, Meep2.Runtime.Verifying.PeerTrusts.Of(_trust, _options.MeepNames), PeerKey,
            _options.Remote?.Url, Log) { Join = _options.RaftJoin });
        _raft.Start(Meep2.Modules.MeepInboxes.Of(_identity.Id));
        // Its machines, for Change and Check: the group's while it's in one, its own otherwise (change-check.md).
        _machines = new DaemonMachines(_raft, _options.Plugins.Home);
        // Its standby pipelines: run here while it leads the group, followed here while another member does (standby.md).
        _standby = new Standby.StandbyHost(_raft, new Standby.StandbyHostOptions(_identity.Id, Meep2.Runtime.Verifying.PeerTrusts.Of(_trust, _options.MeepNames), Log));
        _standby.Start(Meep2.Modules.MeepInboxes.Of(_identity.Id));
        // Its merged pipelines: run on every member that loads them, each pulling the others' state (merging.md).
        _merge = new Merge.MergeHost(_raft, new Merge.MergeHostOptions(_identity.Id, Meep2.Runtime.Verifying.PeerTrusts.Of(_trust, _options.MeepNames), Log));
        _merge.Start(Meep2.Modules.MeepInboxes.Of(_identity.Id));
        _control = new ControlSocket(Access, new DaemonApi(this).RouteAsync, _stopping.Token) { MeepHost = _identity.Id };
        await _control.StartAsync(socket, _options.Remote, cancellationToken).ConfigureAwait(false);
        _opened = true;
        if (group is { } groupId && !OperatingSystem.IsWindows())
            SocketSharing.Share(socket, _options.Plugins.Home, _options.SocketGroup!, groupId);
        Log($"meep daemon {Build.Version} is listening on {socket}{(group is null ? "" : $", shared with the group {_options.SocketGroup}")}");
        if (_options.Remote is { } remote)
            Log($"meep daemon takes clients with credentials at {remote.Url}{(remote.ClientCertificate == Meep2.Modules.ClientCertificates.Required ? ", which must show a certificate from a root in the trust store" : "")}");
        // The trust store is read and watched from now, so one that can't be read is reported as the daemon starts.
        _ = _trust.Current;
        _marks.Reload();
        _pruning = PruneEveryAsync(_stopping.Token);
        await StartConfiguredAsync(cancellationToken).ConfigureAwait(false);
    }

    // The pipelines its command line and settings file name. A file that doesn't load is logged, not fatal.
    private async Task StartConfiguredAsync(CancellationToken cancellationToken)
    {
        foreach (var start in _options.Start)
        {
            try
            {
                await StartPipelineAsync(start.Path, start.DeveloperMode, start.Watch, cancellationToken).ConfigureAwait(false);
            }
            catch (DaemonException exception)
            {
                Log($"[{Path.GetFileNameWithoutExtension(start.Path)}] {exception.Message}");
                foreach (var detail in exception.Details)
                    Log($"  {detail}");
            }
        }
    }

    /// <summary>Opens the control socket and runs until <paramref name="cancellationToken"/> is cancelled or a client asks it to stop.</summary>
    /// <param name="cancellationToken">Cancelled to stop it, such as by Ctrl+C.</param>
    /// <param name="cancelledBecause">
    /// Why <paramref name="cancellationToken"/> was cancelled, such as "it was sent SIGTERM", for the log (Q785); asked
    /// once it has been.
    /// </param>
    public async Task RunAsync(CancellationToken cancellationToken = default, Func<string?>? cancelledBecause = null)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopRequested.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopAsync(cancelledBecause?.Invoke() ?? "the program running it cancelled it").ConfigureAwait(false);
        }
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Stops every pipeline, letting their messages finish, then closes the socket. Called again, it waits for the first
    /// call's stop to finish.
    /// </summary>
    /// <param name="reason">
    /// Why it's stopping, written to the log after "meep daemon is stopping, because", such as "it was sent SIGTERM"
    /// (Q785). Only the first call's is written.
    /// </param>
    public Task StopAsync(string? reason = null)
    {
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _stop, stopping.Task, null) is { } already)
            return already;
        Volatile.Write(ref _stopped, 1);
        _ = StopOnceAsync(reason, stopping);
        return stopping.Task; // every caller waits on the same task, which carries any error
    }

    private async Task StopOnceAsync(string? reason, TaskCompletionSource stopping)
    {
        try
        {
            await StopEverythingAsync(reason).ConfigureAwait(false);
            stopping.SetResult();
        }
        catch (Exception exception)
        {
            stopping.SetException(exception);
        }
    }

    private async Task StopEverythingAsync(string? reason)
    {
        // One that never opened its socket, such as one that found another daemon on it, has nothing to say it stopped.
        if (_opened)
            Log(reason is null ? "meep daemon is stopping" : $"meep daemon is stopping, because {reason}");
        // Standby pipelines that run here go to the member furthest along first, with their last frames (Q581).
        if (_standby is not null)
            await _standby.StopAsync().ConfigureAwait(false);
        foreach (var hosted in _pipelines.Values)
            hosted.Stop();
        await _stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_pipelines.Values.Select(hosted => hosted.Finished)).ConfigureAwait(false);
        await _pruning.ConfigureAwait(false);
        await _secrets.DisposeAsync().ConfigureAwait(false);
        if (_standby is not null)
            await _standby.DisposeAsync().ConfigureAwait(false);
        if (_merge is not null)
            await _merge.DisposeAsync().ConfigureAwait(false);
        if (_raft is not null)
            await _raft.DisposeAsync().ConfigureAwait(false);
        _machines?.Dispose();
        if (_control is not null)
            await _control.DisposeAsync().ConfigureAwait(false);
        _inboxes?.Dispose();
        // Only its own socket: one it found another daemon on is still that daemon's.
        if (_opened)
            TryDelete(SocketPath);
        if (_runtime.IsValueCreated)
            _runtime.Value.Dispose();
        _stopRequested.TrySetResult();
        if (_opened)
            Log("meep daemon has stopped");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _meepHosts?.Dispose();
        Access.Dispose();
        _trust.Dispose();
        _stopping.Dispose();
    }

    /// <summary>
    /// Loads a pipeline file and starts it, returning once it's running. One of the same name that has ended is
    /// replaced.
    /// </summary>
    /// <exception cref="DaemonException">A pipeline of that name is running already, or the file didn't load.</exception>
    public async Task<HostedPipeline> StartPipelineAsync(string path, bool developerMode = false, CancellationToken cancellationToken = default) =>
        await StartPipelineAsync(path, developerMode, watch: false, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Loads a pipeline file and starts it, returning once it's running, and if <paramref name="watch"/> is set,
    /// reloads it whenever the file changes (goal 4).
    /// </summary>
    /// <exception cref="DaemonException">A pipeline of that name is running already, or the file didn't load.</exception>
    public async Task<HostedPipeline> StartPipelineAsync(string path, bool developerMode, bool watch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        PipelineAddress address;
        try
        {
            address = PipelineAddress.Parse(path);
        }
        catch (FormatException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
        return await StartPipelineAsync(address, developerMode, watch, text: null, name: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a pipeline from its address (goal 7), or from <paramref name="text"/> sent over the socket, called
    /// <paramref name="name"/>.
    /// </summary>
    /// <exception cref="DaemonException">A pipeline of that name is running already, or it didn't load.</exception>
    public Task<HostedPipeline> StartPipelineAsync(PipelineAddress address, bool developerMode, bool watch, string? text, string? name, CancellationToken cancellationToken = default) =>
        StartPipelineAsync(address, developerMode, watch, text, name, starter: null, cancellationToken);

    /// <summary>
    /// Starts a pipeline as <see cref="StartPipelineAsync(PipelineAddress, bool, bool, string?, string?, CancellationToken)"/>
    /// does, for a client whose credential started it: the pipeline holds no more of Meep's permissions than
    /// <paramref name="starter"/>'s credential does. Null for the daemon's own user.
    /// </summary>
    internal async Task<HostedPipeline> StartPipelineAsync(PipelineAddress address, bool developerMode, bool watch, string? text, string? name, PipelineStarter? starter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (Volatile.Read(ref _stopped) != 0)
            throw new DaemonException(503, "The daemon is stopping.");
        if (text is not null)
            address = new PipelineAddress(PipelineOrigin.Text, name ?? "pipeline");
        if (watch && !address.IsFile)
            throw new DaemonException(400, $"Only a file on this machine can be watched, and {address} isn't one.");
        var hosted = Reserve(name ?? address.Name, address, developerMode);
        hosted.Starter = starter;
        var bootstrap = new PipelineBootstrap(hosted, Log, _options, new HostServices(_trust, _marks, _secrets) { Machines = Machines, Standby = StandbyHost, Merge = MergeHost });
        var pipeline = bootstrap.Build(text, _options.Catalog, ((ISubscriptionHost)this).Identity.Id);
        hosted.Bootstrap = pipeline;
        hosted.Finished = Task.Run(() => RunBootstrapAsync(hosted, bootstrap, pipeline), CancellationToken.None);

        if (!await bootstrap.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            await hosted.Finished.ConfigureAwait(false);
            throw new DaemonException(400, $"{hosted.Name} didn't load.", bootstrap.Problems);
        }
        foreach (var warning in hosted.Warnings)
            Log($"[{hosted.Name}] {warning}");
        if (watch)
            hosted.Watch(Log);
        // A standby pipeline runs only where the group's leader is; it says which as it starts or stands by.
        var what = hosted.Pipeline?.RunsAsStandby == true ? "is loaded, as a standby pipeline," : "is running,";
        Log($"[{hosted.Name}] {what} from {address}{(watch ? ", and reloads when it changes" : "")}");
        return hosted;
    }

    /// <summary>The verbs of the daemon's own build, without any plugin's.</summary>
    internal static ModuleRegistry OwnVerbs() => new ModuleRegistry().AddAssembly(CoreModules.Assembly).AddAssembly(RuntimeModules.Assembly);

    // Lists a new pipeline under name, with the core verbs, replacing one of that name that has ended.
    private HostedPipeline Reserve(string name, PipelineAddress address, bool developerMode)
    {
        var registry = OwnVerbs();
        registry.Add<WriteLine, WriteLineParameters>("WriteLine", parameters => new WriteLine(parameters, _options.Output));
        var plugins = _options.Plugins with { DeveloperMode = _options.Plugins.DeveloperMode || developerMode };
        var hosted = new HostedPipeline(name, address, registry, plugins, Signal);
        while (!_pipelines.TryAdd(name, hosted))
        {
            if (_pipelines.TryGetValue(name, out var existing) && existing.Ended is null)
                throw new DaemonException(409, $"A pipeline called {name} is {existing.State} already. Stop it first with: meep stop {name}");
            if (existing is not null)
                _pipelines.TryRemove(new KeyValuePair<string, HostedPipeline>(name, existing));
        }
        return hosted;
    }

    // Runs the bootstrap until the daemon stops or the pipeline ends, then lists it as ended, or takes it off the list
    // if it never loaded, was stopped, or isn't to be kept.
    private async Task RunBootstrapAsync(HostedPipeline hosted, PipelineBootstrap bootstrap, Pipeline pipeline)
    {
        try
        {
            await pipeline.RunAsync(_stopping.Token).ConfigureAwait(false);
        }
        finally
        {
            await pipeline.DisposeAsync().ConfigureAwait(false);
            if (bootstrap.End())
            {
                hosted.End();
                if (hosted.StoppedOnRequest || hosted.KeepFinished == TimeSpan.Zero)
                    _pipelines.TryRemove(new KeyValuePair<string, HostedPipeline>(hosted.Name, hosted));
                Log($"[{hosted.Name}] has {hosted.State}, because {hosted.Reason}");
            }
            else
            {
                _pipelines.TryRemove(new KeyValuePair<string, HostedPipeline>(hosted.Name, hosted));
            }
        }
    }

    /// <summary>
    /// Stops a pipeline, letting its messages finish, and waits for it. One that has ended already is taken off the
    /// list.
    /// </summary>
    /// <exception cref="DaemonException">There's no pipeline of that name.</exception>
    public async Task StopPipelineAsync(string name)
    {
        var hosted = Find(name);
        if (hosted.Ended is not null)
        {
            _pipelines.TryRemove(new KeyValuePair<string, HostedPipeline>(name, hosted));
            return;
        }
        hosted.Stop();
        await hosted.Finished.ConfigureAwait(false);
    }

    /// <summary>The state folder of the pipeline called <paramref name="name"/>, whether it's running or not.</summary>
    internal string StateFolderOf(string name) => Meep2.Codec.State.StateFolder.For(_options.Plugins.Home, name);

    /// <summary>The pipeline called <paramref name="name"/>.</summary>
    /// <exception cref="DaemonException">There's none of that name.</exception>
    internal HostedPipeline Find(string name) =>
        _pipelines.TryGetValue(name, out var hosted)
            ? hosted
            : throw new DaemonException(404, $"There's no pipeline called {name}." + (_pipelines.IsEmpty ? " Nothing is running." : $" The daemon has: {string.Join(", ", _pipelines.Keys.Order())}."));

    /// <summary>Takes pipelines off the list once they've been listed for as long as their files ask. Returns whether it took any.</summary>
    internal bool Prune()
    {
        var now = DateTimeOffset.UtcNow;
        var pruned = false;
        foreach (var (name, hosted) in _pipelines)
        {
            if (hosted.Expired(now))
                pruned |= _pipelines.TryRemove(new KeyValuePair<string, HostedPipeline>(name, hosted));
        }
        return pruned;
    }

    // Prunes on a timer too, so ended pipelines go though nobody asks for the list (M1), telling subscriptions.
    private async Task PruneEveryAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(_options.PruneEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(stopping).ConfigureAwait(false))
            {
                if (Prune())
                    Signal();
            }
        }
        catch (OperationCanceledException)
        {
            // The daemon is stopping.
        }
    }

    /// <summary>Reads the marks on databases and files again now, as <c>meep mark</c> asks once it has changed one.</summary>
    internal void ReloadMarks() => _marks.Reload();

    /// <summary>Writes a line to the daemon's log.</summary>
    internal void Log(string text)
    {
        lock (_logging)
            _options.Log.WriteLine(text);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Left for next time; the next daemon removes a socket nothing answers on.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
    }
}

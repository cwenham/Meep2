using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meep2.Codec.State;
using Meep2.Daemon.Subscriptions;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Editing;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.Plugins;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// The daemon's API, whether a request came by HTTP or over a WebSocket: each route, the capability it needs, and its
/// handler. See <see cref="MeepDaemon"/> for the routes.
/// </summary>
/// <param name="daemon">The daemon whose pipelines it reports on and changes.</param>
internal sealed class DaemonApi(MeepDaemon daemon)
{
    /// <summary>
    /// The longest pipeline text a client may send to start (Q236): 4 MiB, as for a pipeline from a URL, counted in
    /// UTF-8 once it's out of its JSON.
    /// </summary>
    internal const int MaxPipelineText = PipelineSources.MaxDownload;

    /// <summary>Answers a request, once its client is found to have the capability its route needs.</summary>
    /// <exception cref="DaemonException">There's no such route, the client may not use it, or it failed.</exception>
    public async Task<ApiReply> RouteAsync(ApiRequest request)
    {
        daemon.Prune();
        return (request.Method, request.Parts) switch
        {
            ("GET", []) => Allowed(request, Capabilities.None, () => About(request.Access)),
            ("GET", ["mcp"]) => Allowed(request, Capabilities.Observe, Mcp),
            ("GET", ["verbs"]) => Allowed(request, Capabilities.Observe, () => Verbs(request)),
            ("GET", ["marks", "effects"]) => Allowed(request, Capabilities.Observe, MarkEffects),
            ("GET", ["listener"]) => Allowed(request, Capabilities.Observe, () => Answer.Json(200, daemon.Listener, DaemonJson.Default.ListenerInfo)),
            ("POST", ["subscribe"]) => Allowed(request, Capabilities.Observe, () => Subscribe(request)),
            ("POST", ["stop"]) => Allowed(request, Capabilities.Control, () => Stop(request)),
            ("GET", ["pipelines"]) => Allowed(request, Capabilities.Observe, List),
            ("POST", ["pipelines"]) => await AllowedAsync(request, Capabilities.Control, () => StartAsync(request)).ConfigureAwait(false),
            ("GET", ["pipelines", var name]) => Allowed(request, Capabilities.Observe, () => Answer.Json(200, daemon.Find(name).Detail(), DaemonJson.Default.PipelineDetail)),
            ("DELETE", ["pipelines", var name]) => await AllowedAsync(request, Capabilities.Control, () => StopAsync(name)).ConfigureAwait(false),
            ("GET", ["pipelines", var name, "graph"]) => Allowed(request, Capabilities.Observe, () => Answer.Json(200, daemon.Find(name).Graph(), DaemonJson.Default.PipelineGraph)),
            ("GET", ["pipelines", var name, "stats"]) => Allowed(request, Capabilities.Observe, () => Stats(daemon.Find(name), request.Query)),
            ("GET", ["pipelines", var name, "modules", var module, "tap"]) => Allowed(request, Capabilities.Observe, () => Tap(daemon.Find(name), module, request)),
            ("POST", ["pipelines", var name, "modules", var module, "inject"]) => Allowed(request, Capabilities.Inject, () => Inject(daemon.Find(name), module, request)),
            ("GET", ["pipelines", var name, "source"]) => Allowed(request, Capabilities.Observe, () => Source(name)),
            ("GET", ["pipelines", var name, "state"]) => await StateAllowedAsync(request, MeepPermissions.StateRead, name, () => StateAsync(name, request)).ConfigureAwait(false),
            ("DELETE", ["pipelines", var name, "state"]) => await StateAllowedAsync(request, MeepPermissions.StateWrite, name, () => ClearStateAsync(name, request)).ConfigureAwait(false),
            ("POST", ["pipelines", var name, "reload"]) => await AllowedAsync(request, Capabilities.Control, () => ReloadAsync(name, request)).ConfigureAwait(false),
            ("POST", ["pipelines", var name, "edits"]) => await AllowedAsync(request, Capabilities.Control, () => EditAsync(daemon.Find(name), request)).ConfigureAwait(false),
            ("GET", ["machines"]) => await StateAllowedAsync(request, MeepPermissions.StateRead, MachinesScope, () => ListMachinesAsync(request)).ConfigureAwait(false),
            ("DELETE", ["machines", var model]) => await StateAllowedAsync(request, MeepPermissions.StateWrite, MachinesScope, () => ForgetMachinesAsync(model, null, request)).ConfigureAwait(false),
            ("DELETE", ["machines", var model, var machine]) => await StateAllowedAsync(request, MeepPermissions.StateWrite, MachinesScope, () => ForgetMachinesAsync(model, machine, request)).ConfigureAwait(false),
            ("GET", ["raft"]) => await AllowedAsync(request, Capabilities.Observe, async () => Answer.Json(200, await daemon.Raft.StatusAsync().ConfigureAwait(false) with { Standby = daemon.StandbyHost.Status(), Merging = daemon.MergeHost.Status() }, DaemonJson.Default.RaftStatus)).ConfigureAwait(false),
            ("GET", ["raft", "notes"]) => await AllowedAsync(request, Capabilities.Observe, async () => Answer.Json(200, await daemon.Raft.NotesAsync(request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftNotes)).ConfigureAwait(false),
            ("POST", ["raft", "init"]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(201, await daemon.Raft.InitAsync(Body(request, DaemonJson.Default.RaftInitRequest) ?? new RaftInitRequest(null, null, null)).ConfigureAwait(false), DaemonJson.Default.RaftStatus)).ConfigureAwait(false),
            ("POST", ["raft", "members"]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(200, await daemon.Raft.AddAsync(Body(request, DaemonJson.Default.RaftAddRequest) ?? throw new DaemonException(400, "Adding a member needs its address, as in {\"address\": \"strawberry.local\"}."), request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftChange)).ConfigureAwait(false),
            ("DELETE", ["raft", "members", var member]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(200, await daemon.Raft.RemoveAsync(member, request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftChange)).ConfigureAwait(false),
            ("POST", ["raft", "leader"]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(200, await daemon.Raft.LeadAsync((Body(request, DaemonJson.Default.RaftLeadRequest) ?? throw new DaemonException(400, "Handing leadership on needs the member, as in {\"member\": \"6d8cf2cf\"}.")).Member, request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftChange)).ConfigureAwait(false),
            ("POST", ["raft", "notes"]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(201, await daemon.Raft.NoteAsync((Body(request, DaemonJson.Default.RaftNoteRequest) ?? throw new DaemonException(400, "A note needs its text, as in {\"text\": \"hello\"}.")).Text, request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftNote)).ConfigureAwait(false),
            ("POST", ["raft", "leave"]) => await AllowedAsync(request, Capabilities.Control, async () =>
                Answer.Json(200, await daemon.Raft.LeaveAsync(request.Query.GetValueOrDefault("force") is "true" or "1", request.Aborted).ConfigureAwait(false), DaemonJson.Default.RaftChange)).ConfigureAwait(false),
            _ => throw new DaemonException(404, $"The daemon has nothing at {request.Method} /{string.Join('/', request.Parts.Select(Uri.EscapeDataString))}."),
        };
    }

    /// <summary>
    /// The running pipelines' MCP servers: addresses a gateway can connect to, with the vault secret that opens each.
    /// A module names itself with <see cref="Meep2.SDK.Modules.ListeningService"/>; the daemon reports it here.
    /// </summary>
    internal static List<ListenInfo> McpServers(IEnumerable<HostedPipeline> pipelines) =>
        McpServers(Listening(pipelines));

    internal static List<ListenInfo> McpServers(IEnumerable<ListenInfo> listens) =>
        [.. listens.Where(listen => listen.Protocol == "mcp")];

    /// <summary>Where the running pipelines' Listens are bound now.</summary>
    internal static List<ListenInfo> Listening(IEnumerable<HostedPipeline> pipelines)
    {
        var listening = new List<ListenInfo>();
        foreach (var hosted in pipelines.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (hosted.Ended is not null || hosted.Pipeline is not { } pipeline || hosted.Live is not { } live)
                continue;
            var keys = live.ModuleKeys();
            foreach (var at in pipeline.GetListening())
            {
                listening.Add(new ListenInfo(hosted.Name, keys.GetValueOrDefault(at.Module) ?? "", at.Module.ToString(), at.Address)
                {
                    Protocol = at.Service?.Protocol,
                    Token = at.Service?.Token,
                });
            }
        }
        return listening;
    }

    /// <summary>
    /// Where the running pipelines' Fetches and Sends send, as their addresses say: those that reach the network, by
    /// an address fixed when the pipeline started or worked out for each message.
    /// </summary>
    internal static List<SendInfo> Sending(IEnumerable<HostedPipeline> pipelines)
    {
        var sending = new List<SendInfo>();
        foreach (var hosted in pipelines.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (hosted.Ended is not null || hosted.Pipeline is not { } pipeline || hosted.Live is not { } live)
                continue;
            var keys = live.ModuleKeys();
            foreach (var to in pipeline.GetSending())
            {
                if (SendInfoOf(hosted.Name, keys, to) is { } send)
                    sending.Add(send);
            }
        }
        return sending;
    }

    // A Fetch's or Send's address, if it's somewhere on the network.
    private static SendInfo? SendInfoOf(string pipeline, IReadOnlyDictionary<ModuleInfo, string> keys, SendingTo to)
    {
        var endpoint = to.Computed ? Peers.EndpointOfTemplate(to.Address) : Peers.EndpointOf(to.Address);
        if (!to.Computed && endpoint is null)
            return null; // a file, or a Listen's name, rather than somewhere on the network
        if (to.Computed && endpoint is null && to.Address.TrimStart('"') is var written
            && (written.StartsWith('/') || written.StartsWith('~') || written.StartsWith('.') || written.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
            return null;
        return new SendInfo(pipeline, keys.GetValueOrDefault(to.Module) ?? "", to.Module.ToString(), to.Address)
        {
            Computed = to.Computed,
            Endpoint = endpoint,
        };
    }

    private static ApiReply Allowed(ApiRequest request, Capabilities need, Func<ApiReply> handler)
    {
        DaemonAccess.Require(request.Capabilities, need);
        return handler();
    }

    private static async Task<ApiReply> AllowedAsync<T>(ApiRequest request, Capabilities need, Func<Task<T>> handler)
        where T : ApiReply
    {
        DaemonAccess.Require(request.Capabilities, need);
        return await handler().ConfigureAwait(false);
    }

    // A route on one pipeline's state: the daemon's own user may use it; a client needs the permission for the
    // pipeline, as in meep.state.read:greenhouse, rather than a meep.daemon.* one.
    private async Task<ApiReply> StateAllowedAsync(ApiRequest request, string permission, string name, Func<Task<Answer>> handler)
    {
        if (request.Access.Client is { } client && daemon.Access.Gate.WhyNot(client, $"{permission}:{name}") is { } why)
            throw new DaemonException(403, $"That needs {permission} for {name}. {why}");
        return await handler().ConfigureAwait(false);
    }

    // How sensitive a message a request may see the content of: what its reveal= asks for, if its client may (Q847).
    private Sensitivity RevealOf(ApiRequest request)
    {
        if (request.Query.GetValueOrDefault("reveal") is not { Length: > 0 } asked)
            return Sensitivity.Unmarked;
        if (LevelNames.ReadRevealed(asked, out var whyNot) is not { } level)
            throw new DaemonException(400, whyNot);
        daemon.Access.Reveal(request.Access, level);
        return level;
    }

    // What a client's meep.state.read or .write must be scoped to for the daemon's machines, as in
    // meep.state.read:machines, since they belong to no one pipeline (Q561).
    internal const string MachinesScope = "machines";

    // GET /marks/effects: what the marks, read again now, would have loading each running pipeline say (Q937). A pipeline
    // carries on whatever they are, with each message judged as it comes.
    private Answer MarkEffects()
    {
        daemon.ReloadMarks();
        var effects = new List<MarkEffects>();
        foreach (var hosted in daemon.Hosted.OrderBy(h => h.Name, StringComparer.Ordinal))
        {
            if (hosted.Ended is not null || hosted.Live?.MarkProblems() is not { Count: > 0 } problems)
                continue;
            effects.Add(new MarkEffects(hosted.Name, [.. problems.Select(p => p.ToString())]));
        }
        return Answer.Json(200, effects, DaemonJson.Default.IReadOnlyListMarkEffects);
    }

    // GET /machines: the daemon's machines, where it keeps them now; ?model=<name> lists one model's (Q561), and
    // ?reveal=<level> names those that marked messages moved.
    private async Task<Answer> ListMachinesAsync(ApiRequest request)
    {
        var store = daemon.Machines;
        var members = (await daemon.Raft.StatusAsync().ConfigureAwait(false)).Members;
        var model = request.Query.GetValueOrDefault("model");
        var machines = MachineReports.Of(store.All(), model, RevealOf(request));
        var models = store.Models()
            .Where(m => model is null || m.Key == model)
            .Select(m => new MachineModelDetail(m.Key, m.Value.Hash, ByHost(m.Value.By, members)))
            .ToList();
        return Answer.Json(200, new MachineList(store.Describe, models, machines), DaemonJson.Default.MachineList);
    }

    // "flip on 69242ed7-…" becomes "flip on strawberry.local", the host in that member's Raft address, as people know it.
    private static string ByHost(string by, IReadOnlyList<RaftMemberStatus> members)
    {
        var at = by.LastIndexOf(" on ", StringComparison.Ordinal);
        if (at < 0)
            return by;
        var id = by[(at + 4)..];
        return members.FirstOrDefault(m => m.Id == id) is { } member && Uri.TryCreate(member.Address, UriKind.Absolute, out var address) && address.Host.Length > 0
            ? $"{by[..at]} on {address.Host}"
            : by;
    }

    // DELETE /machines/<model>[/<name>]: forgets one machine, or every machine of a model (Q561).
    private async Task<Answer> ForgetMachinesAsync(string model, string? name, ApiRequest request)
    {
        var store = daemon.Machines;
        var level = name is null ? Sensitivity.Unmarked : store.Read(new Meep2.SDK.Machines.MachineKey(model, name))?.Sensitivity ?? Sensitivity.Unmarked;
        int forgotten;
        try
        {
            forgotten = await store.ForgetAsync(model, name, request.Aborted).ConfigureAwait(false);
        }
        catch (Meep2.SDK.Machines.MachineStoreException exception)
        {
            throw new DaemonException(409, exception.Message);
        }
        daemon.Log($"[machines] forgot {(name is null ? $"every {model}" : level > Sensitivity.Unmarked ? $"one {model}" : $"{model} {name}")} ({forgotten}), by {request.Access.Who}");
        return Answer.Json(200, new MachinesForgotten(store.Describe, model, name, forgotten), DaemonJson.Default.MachinesForgotten);
    }

    // GET /pipelines/<name>/state: what its state folder holds, written first if it's running. ?entries=true lists entries,
    // but for those that may be of marked messages, which take ?reveal=<level> too.
    private async Task<Answer> StateAsync(string name, ApiRequest request)
    {
        var reveal = RevealOf(request);
        var running = daemon.Hosted.FirstOrDefault(h => h.Name == name && h.Ended is null)?.Pipeline;
        if (running is not null)
            await running.FlushStateAsync().ConfigureAwait(false);
        var folder = daemon.StateFolderOf(name);
        if (running is null && !Directory.Exists(folder))
            throw new DaemonException(404, $"There's no saved state for a pipeline called {name}.");
        var entries = request.Query.GetValueOrDefault("entries") is "true" or "1";
        var standby = daemon.StandbyHost.Status().FirstOrDefault(s => s.Pipeline == name);
        var merging = daemon.MergeHost.Status().FirstOrDefault(s => s.Pipeline == name);
        var report = StateReports.Read(folder, name, running is not null, entries, reveal) with { Standby = standby, Merging = merging };
        if (running?.LiveContainers() is { Count: > 0 } live)
            report = report with { Containers = [.. report.Containers.Select(c => StateReports.WithLive(c, live))] };
        return Answer.Json(200, report, DaemonJson.Default.StateDetail);
    }

    // DELETE /pipelines/<name>/state: forgets its state, or ?module=<number or verb>'s, or with ?removed=true what's set
    // aside from modules taken out of it. One running is stopped, cleared and started again (Q506).
    private async Task<Answer> ClearStateAsync(string name, ApiRequest request)
    {
        var module = request.Query.GetValueOrDefault("module");
        var removed = request.Query.GetValueOrDefault("removed") is "true" or "1";
        var folder = daemon.StateFolderOf(name);
        var hosted = daemon.Hosted.FirstOrDefault(h => h.Name == name && h.Ended is null);
        if (hosted is null)
            return Answer.Json(200, new StateCleared(name, Clear(folder, module, removed, name), false), DaemonJson.Default.StateCleared);
        if (hosted.Edited)
            throw new DaemonException(409, $"{name} has edits that aren't in its file, which starting it again would lose. Save them, or stop it first.");
        var text = hosted.Address.Origin == PipelineOrigin.Text ? hosted.SourceText : null;
        await daemon.StopPipelineAsync(name).ConfigureAwait(false);
        IReadOnlyList<string> forgotten;
        try
        {
            forgotten = Clear(folder, module, removed, name);
        }
        finally
        {
            await daemon.StartPipelineAsync(hosted.Address, hosted.Plugins.DeveloperMode, hosted.Watching, text, name, hosted.Starter, CancellationToken.None).ConfigureAwait(false);
        }
        daemon.Log($"[{name}] was started again with its state {(removed ? "set aside from removed modules cleared" : module is null ? "cleared" : $"for module {module} cleared")}, by {request.Access.Who}");
        return Answer.Json(200, new StateCleared(name, forgotten, true), DaemonJson.Default.StateCleared);
    }

    private static IReadOnlyList<string> Clear(string folder, string? module, bool removed, string name)
    {
        try
        {
            return StateReports.Clear(folder, module, removed);
        }
        catch (StateFolderLockedException exception)
        {
            throw new DaemonException(409, $"{name}'s state is open in another process, such as meep run --state. Stop that first.", [exception.Message]);
        }
    }

    // GET /mcp: the pipeline servers a gateway can discover, rather than a list it must be configured with.
    private Answer Mcp() =>
        Answer.Json(200, McpServers(daemon.Hosted), DaemonJson.Default.IReadOnlyListListenInfo);

    // GET /verbs: the verbs of the daemon's own build, or with ?pipeline=<name>, those a pipeline has, its plugins'
    // included. Where each class is written leaves out the path on the machine that built it.
    private Answer Verbs(ApiRequest request)
    {
        var registry = request.Query.GetValueOrDefault("pipeline") is { } name ? RegistryOf(daemon.Find(name)) : MeepDaemon.OwnVerbs();
        return Answer.Json(200, new VerbList([.. VerbCatalogue.Describe(registry).Select(v => v with { Source = v.Source is { } source ? source with { File = null } : null })]), DaemonJson.Default.VerbList);
    }

    // The verbs a pipeline has now, which a live change can add a plugin to.
    private static ModuleRegistry RegistryOf(HostedPipeline hosted) =>
        hosted.Live?.Registry ?? hosted.Registry
        ?? throw new DaemonException(409, hosted.Ended is null ? $"{hosted.Name} isn't running yet." : $"{hosted.Name} has ended, and its verbs went with it.");

    // GET /: the daemon, and who the client is and what it may do.
    private Answer About(AccessGrant access)
    {
        var identity = ((ISubscriptionHost)daemon).Identity;
        return Answer.Json(200, new DaemonInfo(identity.Build.Version, Environment.ProcessId, daemon.SocketPath, CapabilityNames.Of(access.Capabilities), [.. daemon.Names.Order()])
        {
            Client = access.Who,
            Commit = identity.Build.Commit,
            Uncommitted = identity.Build.Uncommitted,
            Id = identity.Id,
            Names = identity.Names,
            Addresses = identity.Addresses,
            Listening = Listening(daemon.Hosted),
            Sending = Sending(daemon.Hosted),
            Clock = DaemonClock.Now,
        }, DaemonJson.Default.DaemonInfo);
    }

    private SubscribeReply Subscribe(ApiRequest request) => new(new Subscription(SubscriptionPlan.Parse(request.Json), daemon));

    // POST /stop: the log says who asked, and how they reached the daemon (Q786).
    private Answer Stop(ApiRequest request)
    {
        var reason = $"it was asked by {request.Access.Who}, {request.Origin}";
        _ = Task.Run(() => daemon.StopAsync(reason));
        return new Answer(202, null);
    }

    private Answer List() =>
        Answer.Json(200, (IReadOnlyList<PipelineSummary>)[.. daemon.Hosted.OrderBy(p => p.Name).Select(p => p.Summary())], DaemonJson.Default.IReadOnlyListPipelineSummary);

    // POST /pipelines: starts a pipeline from its address, or from the text sent.
    private async Task<Answer> StartAsync(ApiRequest request)
    {
        var start = request.Json is { } json
            ? Deserialize(json, DaemonJson.Default.StartRequest)
            : throw new DaemonException(400, "Starting a pipeline needs a JSON body, such as {\"path\": \"/home/you/ticker.meep\"}.");
        if (start.Text is { } text && Encoding.UTF8.GetByteCount(text) > MaxPipelineText)
            throw new DaemonException(413, $"A pipeline's text can be at most {MaxPipelineText / (1024 * 1024)} MiB, as one from a URL can.");
        // A client with a credential starts a pipeline that holds no more of Meep's permissions than it does.
        var starter = request.Access.Client is { } client ? daemon.Access.Gate.StarterOf(client) : null;
        PipelineAddress address;
        try
        {
            address = start.Text is not null ? new PipelineAddress(PipelineOrigin.Text, start.Name ?? "pipeline") : PipelineAddress.Parse(start.Path);
        }
        catch (FormatException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
        var hosted = await daemon.StartPipelineAsync(address, start.DeveloperMode, start.Text is null && start.Watch, start.Text, start.Name, starter, request.Aborted).ConfigureAwait(false);
        if (starter is not null)
            daemon.Log($"[{hosted.Name}] was started by {request.Access.Who}, so it holds no more than {(starter.Permissions.Count == 0 ? "nothing" : string.Join(", ", starter.Permissions))}");
        return Answer.Json(201, hosted.Summary(), DaemonJson.Default.PipelineSummary);
    }

    private async Task<Answer> StopAsync(string name)
    {
        await daemon.StopPipelineAsync(name).ConfigureAwait(false);
        return new Answer(204, null);
    }

    private Answer Source(string name)
    {
        var hosted = daemon.Find(name);
        var text = hosted.SourceText ?? throw new DaemonException(409, $"{name} isn't running yet."); // one that has ended still shows what it ran
        return Answer.Json(200, new SourceText(hosted.Path, text, hosted.Edited), DaemonJson.Default.SourceText);
    }

    private async Task<Answer> ReloadAsync(string name, ApiRequest request)
    {
        var hosted = daemon.Find(name);
        LiveOf(hosted);
        var change = await hosted.ReloadAsync(request.Query.GetValueOrDefault("force") is "true" or "1", request.Aborted).ConfigureAwait(false);
        if (!change.Applied)
            throw new DaemonException(400, $"{name}'s file doesn't load, so it runs as it was.", [.. change.Diagnostics.Where(d => d.IsError).Select(d => d.ToString())]);
        daemon.Log($"[{name}] reloaded: {HostedPipeline.Summary(change.Report!)}");
        return Answer.Json(200, Reloading.Describe(change), DaemonJson.Default.ChangeResult);
    }

    // A request's JSON body, or null if it has none.
    private static T? Body<T>(ApiRequest request, JsonTypeInfo<T> type) where T : class =>
        request.Json is { } json ? Deserialize(json, type) : null;

    private static T Deserialize<T>(JsonElement json, JsonTypeInfo<T> type)
    {
        try
        {
            return json.Deserialize(type) ?? throw new DaemonException(400, "The request needs a JSON body.");
        }
        catch (JsonException exception)
        {
            throw new DaemonException(400, $"The request's JSON isn't what the daemon expects: {exception.Message}");
        }
    }

    private static Pipeline Running(HostedPipeline hosted) =>
        hosted.Pipeline is { IsRunning: true } pipeline && hosted.Ended is null
            ? pipeline
            : throw new DaemonException(409, $"{hosted.Name} isn't running. It's {hosted.State}" + (hosted.Reason is { } reason ? $", because {reason}." : "."));

    private static LivePipeline LiveOf(HostedPipeline hosted) =>
        hosted.Ended is null && hosted.Live is { } live
            ? live
            : throw new DaemonException(409, $"{hosted.Name} isn't running" + (hosted.Ended is null ? " yet." : $". It's {hosted.State}."));

    // Edits the running pipeline's text, changes the pipeline to match, and commits the text to pending (Q32).
    private async Task<Answer> EditAsync(HostedPipeline hosted, ApiRequest request)
    {
        var edit = EditRequestOf(request);
        var live = LiveOf(hosted);
        // An edit runs with the pipeline's own credential, so a client may only edit a pipeline that holds nothing its
        // own credential doesn't.
        if (request.Access.Client is { } client && daemon.Access.Gate.WhyNotAll(client, live.Pipeline) is { } why)
            throw new DaemonException(403, $"{request.Access.Who} may not edit {hosted.Name}: {why}, so an edit could use it.");
        var edits = edit.Edits!.Select(Reloading.EditOf).ToList();
        var next = await EditedAsync(hosted, live, edits, request.Aborted).ConfigureAwait(false);
        var change = await Reloading.ApplyAsync(live, next, hosted.BaseRegistry, hosted.Plugins, request.Aborted).ConfigureAwait(false);
        if (!change.Applied)
            throw new DaemonException(400, $"After those edits {hosted.Name} wouldn't load, so nothing changed.", [.. change.Diagnostics.Where(d => d.IsError).Select(d => d.ToString())]);
        daemon.Log($"[{hosted.Name}] edited: {string.Join("; ", edits)}. {HostedPipeline.Summary(change.Report!)}");
        hosted.GraphChanged("edit");

        var result = Reloading.Describe(change) with { Text = next.Source.Text };
        result = await SaveAsync(hosted, edit, next.Source.Text, [.. edits.Select(e => e.ToString())], result).ConfigureAwait(false);
        return Answer.Json(200, result, DaemonJson.Default.ChangeResult);
    }

    private static EditRequest EditRequestOf(ApiRequest request)
    {
        var edit = request.Json is { } json
            ? Deserialize(json, DaemonJson.Default.EditRequest)
            : throw new DaemonException(400, "Editing needs a JSON body, such as {\"edits\": [{\"module\": \"Interval\", \"kind\": \"set\", \"name\": \"count\", \"value\": \"5\"}]}.");
        if (edit.Edits is not { Count: > 0 })
            throw new DaemonException(400, "There are no edits to make.");
        return edit;
    }

    // The running pipeline's text with the edits made, by keys if any edit names a module by its key.
    private static async Task<PipelineSyntax> EditedAsync(HostedPipeline hosted, LivePipeline live, List<SourceEdit> edits, CancellationToken cancellationToken)
    {
        try
        {
            return edits.Any(e => e.Kind < EditKind.SetDefault && DraftEditor.NamesByKey(e.Module))
                ? await EditByKeyAsync(hosted, live, edits, cancellationToken).ConfigureAwait(false)
                : SourceEditor.Apply(live.Syntax, edits);
        }
        catch (EditException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
        catch (DraftEditException exception)
        {
            throw new DaemonException(400, exception.Message);
        }
    }

    // Saves an edit's text to the file, a branch or nowhere, as the request says and as where the pipeline came from
    // allows, and says where in the result. Not cancelled when the client goes: the running pipeline has the edit by now,
    // so it's saved whatever.
    private async Task<ChangeResult> SaveAsync(HostedPipeline hosted, EditRequest edit, string text, List<string> described, ChangeResult result)
    {
        if (!edit.Save)
        {
            hosted.EditedApart(described, commit: null);
            return result;
        }
        if (!hosted.Address.IsFile)
        {
            hosted.EditedApart(described, commit: null);
            return result with { NotSaved = $"{hosted.Name} came from {hosted.Path}, not a file on this machine, so there's nowhere to save the edit." };
        }
        return Meep2.Git.PendingBranch.RepositoryOf(hosted.Path) is null
            ? await WriteAsync(hosted, text, described, result).ConfigureAwait(false)
            : await CommitAsync(hosted, edit, text, described, result).ConfigureAwait(false);
    }

    // Not in a repository: the edit goes into the file itself (Q124), so a reload keeps it. The file may be the only copy
    // of someone's work, so it's replaced whole, and the disk has it before the client is told so (Q1018).
    private async Task<ChangeResult> WriteAsync(HostedPipeline hosted, string text, List<string> described, ChangeResult result)
    {
        try
        {
            await WholeFile.WriteTextAsync(hosted.Path, WholeFileReaders.AsUsual, text, waitForDisk: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            hosted.EditedApart(described, commit: null);
            return result with { NotSaved = $"Couldn't write {hosted.Path}: {exception.Message}" };
        }
        hosted.EditedInFile();
        daemon.Log($"[{hosted.Name}] wrote the edit to {hosted.Path}");
        return result with { WrittenTo = hosted.Path };
    }

    private async Task<ChangeResult> CommitAsync(HostedPipeline hosted, EditRequest edit, string text, List<string> described, ChangeResult result)
    {
        var message = edit.Message ?? $"Edit {hosted.Name} while it runs\n\n{string.Join("\n", described.Select(e => "- " + char.ToUpperInvariant(e[0]) + e[1..]))}";
        try
        {
            var commit = await Meep2.Git.PendingBranch.CommitAsync(hosted.Path, text, message, edit.Branch ?? Meep2.Git.PendingBranch.Default).ConfigureAwait(false);
            hosted.EditedApart(described, commit.Sha);
            daemon.Log($"[{hosted.Name}] committed to {commit.Branch} as {commit.Sha[..7]}{(commit.Unsigned is null ? ", signed" : $", unsigned: {commit.Unsigned}")}");
            return result with { Saved = new SavedCommit(commit.Branch, commit.Sha, commit.Repository, commit.Path) { Unsigned = commit.Unsigned } };
        }
        catch (Meep2.Git.PendingBranchException exception)
        {
            hosted.EditedApart(described, commit: null);
            return result with { NotSaved = exception.Message };
        }
    }

    // Makes edits that name modules by their keys in the pipeline's graph, or as +N, the module an earlier edit added
    // (Q199), as meep lsp makes them: each key names the module that has it after the edits before it, keyed as the
    // change will key it, from the running pipeline's keys.
    private static async Task<PipelineSyntax> EditByKeyAsync(HostedPipeline hosted, LivePipeline live, IReadOnlyList<SourceEdit> edits, CancellationToken cancellationToken)
    {
        var running = live.Shape().Modules.ToDictionary(m => m.Info.Number);
        var draft = new PipelineDraft();
        draft.SetBase(live.Syntax, live.Registry, (number, verb) => running.TryGetValue(number, out var module) && module.Info.Verb == verb ? module.Key : null)
            .ValueOrThrow(problem => new DaemonException(500, problem));
        draft.Update(live.Syntax, live.Registry);

        // Texts with other #plugin lines than the running one's have their plugins installed, as the change will.
        using var plugins = new PluginRegistries(new PluginInstaller(hosted.Plugins), new PluginCatalog());
        var path = live.Syntax.Source.Path;
        var made = await DraftEditor.ApplyAsync(
            draft,
            live.Syntax,
            edits,
            text => Meep2.Meeplang.Parsing.MeeplangParser.Parse(new SourceFile(path, text)),
            plugins.Reusing(live.Syntax, live.Registry, hosted.BaseRegistry),
            cancellationToken).ConfigureAwait(false);
        return made.Syntax;
    }

    // A module by its number, its name, or a verb or inflection only one module has.
    private static ModuleInfo FindModule(Pipeline pipeline, string id)
    {
        if (int.TryParse(id, out var number) && pipeline.Modules.FirstOrDefault(m => m.Number == number) is { } numbered)
            return numbered;
        var matches = pipeline.Modules.Where(m => m.Name == id).ToList();
        if (matches.Count == 0)
            matches = [.. pipeline.Modules.Where(m => m.IsCalled(id))];
        return matches switch
        {
            [var one] => one,
            [] => throw new DaemonException(404, $"{pipeline.Name} has no module called {id}. Its modules are {string.Join(", ", pipeline.Modules)}."),
            // Distribute's copies of a named module share its name (Q711), so each is listed with its number.
            _ => throw new DaemonException(400, $"{pipeline.Name} has more than one {id}: {string.Join(", ", matches.Select(m => $"{m} (#{m.Number})"))}. Say which by number."),
        };
    }

    // The modules' counts, every so often, until the pipeline stops or the client goes. A restarted pipeline's
    // counts start again from zero, under the same name. When its graph changes, a graph event says so straight away,
    // followed by its counts.
    private static Events Stats(HostedPipeline hosted, IReadOnlyDictionary<string, string> query)
    {
        var every = TimeSpan.FromSeconds(1);
        if (query.GetValueOrDefault("every") is { Length: > 0 } text
            && !(Meep2.Meeplang.Parsing.Durations.TryParse(text, out every) && every >= TimeSpan.FromMilliseconds(50)))
            throw new DaemonException(400, $"every is a duration of at least 50ms, such as 1s or 500ms, not {text}.");
        Running(hosted);

        return new Events(Stream);

        async IAsyncEnumerable<ApiEvent> Stream([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var told = hosted.GraphNotice.Serial;
            while (!cancellationToken.IsCancellationRequested)
            {
                var noticed = hosted.GraphNoticed;
                if (hosted.GraphNotice is { Notice: { } notice, Serial: var serial } && serial != told)
                {
                    told = serial;
                    yield return new ApiEvent("graph", writer => JsonSerializer.Serialize(writer, notice, DaemonJson.Default.GraphNotice));
                }
                var detail = hosted.Detail();
                yield return new ApiEvent("stats", writer => JsonSerializer.Serialize(writer, detail, DaemonJson.Default.PipelineDetail));
                if (hosted.Ended is not null)
                    break;
                await Task.WhenAny(hosted.Finished, Task.Delay(every, cancellationToken), noticed).ConfigureAwait(false);
            }
            if (!cancellationToken.IsCancellationRequested)
                yield return End($"{hosted.Name} has {hosted.State}" + (hosted.Reason is { } reason ? $", because {reason}." : "."));
        }
    }

    // Each message passing a module, as JSON, until the pipeline stops or the client goes. ?reveal=<level> shows what's in
    // marked ones (Q847).
    private Events Tap(HostedPipeline hosted, string module, ApiRequest request)
    {
        var query = request.Query;
        var pipeline = Running(hosted);
        var info = FindModule(pipeline, module);
        var where = WhereOf(query, hosted.Registry, pipeline.Options.WeekStart);
        var options = new DebugTapOptions { Where = where is null ? null : where.Matches, Sample = SampleOf(query), Reveal = RevealOf(request) };

        return new Events(Stream);

        async IAsyncEnumerable<ApiEvent> Stream([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            DebugTap? tap = null;
            try
            {
                tap = pipeline.Tap(info, options);
            }
            catch (InvalidOperationException)
            {
                // It finished in the meantime.
            }
            if (tap is not null)
            {
                using (tap)
                {
                    // Whoever watches is told once that some are held back, which may be all of them.
                    var toldWithheld = where is null;
                    while (true)
                    {
                        var more = tap.Messages.WaitToReadAsync(cancellationToken).AsTask();
                        if (!toldWithheld && await Task.WhenAny(tap.Withholding, more).ConfigureAwait(false) == tap.Withholding)
                        {
                            toldWithheld = true;
                            yield return Withheld(await tap.Withholding.ConfigureAwait(false));
                        }
                        if (!await more.ConfigureAwait(false))
                            break;
                        while (tap.Messages.TryRead(out var message))
                            yield return Tapped(message, tap, options.Reveal);
                    }
                }
            }
            if (!cancellationToken.IsCancellationRequested)
                yield return End($"{pipeline.Name} has stopped.");
        }
    }

    // A tap's where=, the condition a message has to meet to be shown.
    private static MessageCondition? WhereOf(IReadOnlyDictionary<string, string> query, ModuleRegistry? registry, DayOfWeek weekStart)
    {
        if (query.GetValueOrDefault("where") is not { Length: > 0 } condition)
            return null;
        try
        {
            return MessageCondition.Parse(condition, registry, weekStart);
        }
        catch (FormatException exception)
        {
            throw new DaemonException(400, $"The condition {condition} isn't one Meeplang can read: {exception.Message}");
        }
    }

    // A tap's sample=, the share of messages shown.
    private static double SampleOf(IReadOnlyDictionary<string, string> query)
    {
        var sample = 1.0;
        if (query.GetValueOrDefault("sample") is { Length: > 0 } rate
            && !(double.TryParse(rate, System.Globalization.CultureInfo.InvariantCulture, out sample) && sample is > 0 and <= 1))
            throw new DaemonException(400, $"sample is a share of messages, more than 0 and at most 1, such as 0.1, not {rate}.");
        return sample;
    }

    private static ApiEvent Tapped(Message message, DebugTap tap, Sensitivity reveal)
    {
        var (dropped, withheld) = (tap.Dropped, tap.Withheld);
        return new("message", writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("dropped", dropped);
            writer.WriteNumber("withheld", withheld);
            writer.WritePropertyName("message");
            MessageJson.Write(writer, message, reveal);
            writer.WriteEndObject();
        });
    }

    // That a tap with a condition holds back messages it can't test it on.
    private static ApiEvent Withheld(Sensitivity level)
    {
        var name = SensitivityLevels.NameOf(level);
        var how = level == Sensitivity.Grave ? "Grave messages are never shown." : $"To test and show {name} ones, ask with reveal={name}.";
        return new("withheld", writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("sensitivity", name);
            writer.WriteString("reason", $"Some messages are held back, as testing the condition on them would tell what's in them. {how}");
            writer.WriteEndObject();
        });
    }

    // Text, or JSON, sent into a module as a test.
    // It holds what whoever sent it does (Q311): the pipeline's own credential for the daemon's own user, or the client's.
    private static Answer Inject(HostedPipeline hosted, string module, ApiRequest request)
    {
        var pipeline = Running(hosted);
        var info = FindModule(pipeline, module);
        Message message = request.Json is { } json ? new JsonMessage(json) : new TextMessage(request.Text ?? "");
        try
        {
            pipeline.Inject(info, message, request.Access.Client ?? pipeline.OwnCredential);
        }
        catch (InvalidOperationException exception)
        {
            throw new DaemonException(409, exception.Message);
        }
        return Answer.Json(202, new Injected(message.Id, message.GetType().Name, info.ToString()), DaemonJson.Default.Injected);
    }

    private static ApiEvent End(string reason) => new("end", writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("reason", reason);
        writer.WriteEndObject();
    });
}

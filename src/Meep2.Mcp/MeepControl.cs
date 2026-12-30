using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Meep2.Client;
using Meep2.Shared;
using ModelContextProtocol;

namespace Meep2.Mcp;

/// <summary>The control-plane tools' work, separate from the MCP wire so it can be tested against a daemon directly.</summary>
public sealed class MeepControl(DaemonClient client, MeepMcpOptions options)
{
    /// <summary>The options the server was started with.</summary>
    public MeepMcpOptions Options => options;

    /// <summary>The daemon client the tools use.</summary>
    public DaemonClient Client => client;

    /// <summary>The daemon's version, permissions and pipelines.</summary>
    [Description("The Meep daemon's version, process, socket, permissions and the pipelines it lists.")]
    public async Task<string> StatusAsync(CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var info = await client.InfoAsync(cancellationToken).ConfigureAwait(false);
        if (options.Pipeline is { } only)
        {
            info = info with
            {
                Pipelines = [.. info.Pipelines.Where(name => string.Equals(name, only, StringComparison.Ordinal))],
                Listening = info.Listening is null ? null : [.. info.Listening.Where(listen => string.Equals(listen.Pipeline, only, StringComparison.Ordinal))],
                Sending = info.Sending is null ? null : [.. info.Sending.Where(send => string.Equals(send.Pipeline, only, StringComparison.Ordinal))],
            };
        }
        return Json(info, DaemonJson.Default.DaemonInfo);
    }

    /// <summary>The pipelines running, or the one this server is limited to.</summary>
    [Description("The pipelines the daemon runs, with their state and whether their files are watched.")]
    public async Task<string> PipelinesAsync(CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var pipelines = await client.ListAsync(cancellationToken).ConfigureAwait(false);
        if (options.Pipeline is { } only)
            pipelines = [.. pipelines.Where(pipeline => string.Equals(pipeline.Name, only, StringComparison.Ordinal))];
        return Json(pipelines, DaemonJson.Default.IReadOnlyListPipelineSummary);
    }

    /// <summary>One pipeline's modules and counts.</summary>
    [Description("One pipeline's modules and their counts, with the counts of each link between them.")]
    public async Task<string> PipelineAsync(
        [Description("The pipeline's name, as meep_pipelines lists it.")] string pipeline,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var name = Named(pipeline);
        return Json(await client.GetAsync(name, cancellationToken).ConfigureAwait(false), DaemonJson.Default.PipelineDetail);
    }

    /// <summary>One pipeline's graph.</summary>
    [Description("One pipeline as a graph: its modules, their parameters and spans, and the links between them.")]
    public async Task<string> GraphAsync(
        [Description("The pipeline's name, as meep_pipelines lists it.")] string pipeline,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var name = Named(pipeline);
        return Json(await client.GraphAsync(name, cancellationToken).ConfigureAwait(false), DaemonJson.Default.PipelineGraph);
    }

    /// <summary>One pipeline's counts, as the detail endpoint reports them.</summary>
    [Description("One pipeline's counts now: modules' counts and each link's messages and errors.")]
    public async Task<string> StatsAsync(
        [Description("The pipeline's name, as meep_pipelines lists it.")] string pipeline,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var name = Named(pipeline);
        return Json(await client.GetAsync(name, cancellationToken).ConfigureAwait(false), DaemonJson.Default.PipelineDetail);
    }

    /// <summary>One pipeline's source text.</summary>
    [Description("The Meeplang text a running pipeline was loaded from, with its path and whether it has unsaved edits.")]
    public async Task<string> SourceAsync(
        [Description("The pipeline's name, as meep_pipelines lists it.")] string pipeline,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe);
        var name = Named(pipeline);
        return Json(await client.SourceAsync(name, cancellationToken).ConfigureAwait(false), DaemonJson.Default.SourceText);
    }

    /// <summary>A short sample of the messages passing a module.</summary>
    [Description("Samples messages passing a module for a few seconds. A tap carries request headers and message content, so it is off unless content is allowed. The content of a message marked as sensitive (delicate or above) is left out, with hidden set, and nothing here can show it.")]
    public async Task<string> TapAsync(
        [Description("The pipeline's name.")] string pipeline,
        [Description("The module's name, or its verb and number, as the graph shows it.")] string module,
        [Description("How many messages to collect, at most; 10 unless set.")] int limit = 10,
        [Description("How many seconds to wait for them; 5 unless set.")] int seconds = 5,
        [Description("An optional Meeplang expression selecting messages, such as msg.Count > 3.")] string? where = null,
        [Description("The fraction of messages to sample, from 0.01 to 1; all unless set.")] double sample = 1,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Observe | MeepMcpAllow.Content);
        var name = Named(pipeline);
        if (string.IsNullOrWhiteSpace(module))
            throw new McpException("A module name is required.");
        if (limit is < 1 or > 1000)
            throw new McpException("limit must be between 1 and 1000.");
        if (seconds is < 1 or > 60)
            throw new McpException("seconds must be between 1 and 60.");
        if (sample is <= 0 or > 1)
            throw new McpException("sample must be between 0 (exclusive) and 1.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var messages = new List<JsonObject>();
        try
        {
            // It never asks for marked messages to be revealed, whatever its credential holds: what it's told goes to a model.
            var count = 0;
            await foreach (var tapped in client.TapAsync(name, module, new TapRequest { Where = where, Sample = sample }, timeout.Token).ConfigureAwait(false))
            {
                if (tapped is not TappedMessage message)
                {
                    messages.Add(new JsonObject { ["notice"] = (tapped as TapNotice)?.Text });
                    continue;
                }
                messages.Add(new JsonObject
                {
                    ["dropped"] = message.Dropped,
                    ["withheld"] = message.Withheld,
                    ["message"] = JsonNode.Parse(message.Message.GetRawText()),
                });
                if (++count >= limit)
                    break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The sampling window closed; what arrived is the answer.
        }
        return JsonSerializer.Serialize(messages);
    }

    /// <summary>Puts a message into a module.</summary>
    [Description("Puts a text or JSON message into a running module, as meep inject does.")]
    public async Task<string> InjectAsync(
        [Description("The pipeline's name.")] string pipeline,
        [Description("The module's name, or its verb and number.")] string module,
        [Description("The message to put in.")] string content,
        [Description("Whether content is JSON rather than text; false unless set.")] bool json = false,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Inject);
        var name = Named(pipeline);
        if (string.IsNullOrWhiteSpace(module))
            throw new McpException("A module name is required.");
        return Json(await client.InjectAsync(name, module, content, json, cancellationToken).ConfigureAwait(false), DaemonJson.Default.Injected);
    }

    /// <summary>Starts a pipeline from a file.</summary>
    [Description("Starts a pipeline from a .meep file. Starting changes what the daemon is running, so it needs control.")]
    public async Task<string> StartAsync(
        [Description("The file's path, relative to the allowed root or absolute within it.")] string path,
        [Description("Reload the pipeline whenever its file changes; false unless set.")] bool watch = false,
        [Description("Load unsigned plugins from this machine, as meep run --dev does; false unless set.")] bool developerMode = false,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Control);
        var target = StartPath(path);
        if (options.Pipeline is { } only && !Path.GetFileNameWithoutExtension(target).Equals(only, StringComparison.Ordinal))
            throw new McpException($"This meep-mcp is limited to pipeline '{only}', so it can't start '{target}'.");

        var started = await client.StartAsync(target, developerMode, watch, cancellationToken).ConfigureAwait(false);
        if (options.Pipeline is { } restricted && !started.Name.Equals(restricted, StringComparison.Ordinal))
        {
            await client.StopAsync(started.Name, CancellationToken.None).ConfigureAwait(false);
            throw new McpException($"The started pipeline was '{started.Name}', not the restricted '{restricted}'; it has been stopped.");
        }
        return Json(started, DaemonJson.Default.PipelineSummary);
    }

    /// <summary>Stops a pipeline.</summary>
    [Description("Stops a pipeline, letting messages already in it finish. This can stop something physical, so it needs control.")]
    public async Task<string> StopAsync(
        [Description("The pipeline's name.")] string pipeline,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Control);
        var name = Named(pipeline);
        await client.StopAsync(name, cancellationToken).ConfigureAwait(false);
        return $"Stopped {name}.";
    }

    /// <summary>Reloads a pipeline from its file.</summary>
    [Description("Reloads a pipeline from its file, keeping what can be kept. Needs control.")]
    public async Task<string> ReloadAsync(
        [Description("The pipeline's name.")] string pipeline,
        [Description("Reload even if that would undo edits not saved to the file; false unless set.")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.Control);
        var name = Named(pipeline);
        return Json(await client.ReloadAsync(name, force, cancellationToken).ConfigureAwait(false), DaemonJson.Default.ChangeResult);
    }

    /// <summary>Reads a pipeline's saved state.</summary>
    [Description("Reads a pipeline's saved state, optionally with each container's entries. State may hold business data, so it needs state. The entries of a container that may hold marked messages are left out, with hidden set.")]
    public async Task<string> StateAsync(
        [Description("The pipeline's name.")] string pipeline,
        [Description("Include each container's entries; false unless set.")] bool entries = false,
        CancellationToken cancellationToken = default)
    {
        Require(MeepMcpAllow.State);
        var name = Named(pipeline);
        return Json(await client.StateAsync(name, entries, cancellationToken: cancellationToken).ConfigureAwait(false), DaemonJson.Default.StateDetail);
    }

    // Every tool with a pipeline argument goes through this, so --pipeline restricts the work, not just the listing.
    private string Named(string? pipeline)
    {
        if (string.IsNullOrWhiteSpace(pipeline))
            throw new McpException("A pipeline name is required.");
        if (options.Pipeline is { } only && !string.Equals(pipeline, only, StringComparison.Ordinal))
            throw new McpException($"This meep-mcp is limited to pipeline '{only}'.");
        return pipeline;
    }

    // Only a file under --root (Q649, Q680): never an address, and nothing at all without a root. The tool isn't offered
    // without one; refusing here too is for a caller that calls it anyway.
    private string StartPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("A pipeline file is required.");
        if (options.Root is not { } root)
            throw new McpException("This meep-mcp has no --root, so it starts nothing: give it --root=FOLDER, the folder it may start pipeline files from.");
        var expanded = HomeFolder.Expand(path.Trim());
        if (expanded.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith("git+https://", StringComparison.OrdinalIgnoreCase))
            throw new McpException("This meep-mcp has a root folder, so it can start only files under it.");

        var folder = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(folder, expanded));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var inside = full.StartsWith(folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar, comparison);
        if (!inside)
            throw new McpException($"This meep-mcp may start only pipeline files under {root}.");
        return full;
    }

    private void Require(MeepMcpAllow permission)
    {
        if (options.Allows(permission))
            return;
        throw new McpException($"This meep-mcp wasn't started with --allow={PermissionName(permission)}.");
    }

    private static string PermissionName(MeepMcpAllow permission) => permission switch
    {
        MeepMcpAllow.Observe => "observe",
        MeepMcpAllow.Inject => "inject",
        MeepMcpAllow.Control => "control",
        MeepMcpAllow.State => "state",
        MeepMcpAllow.Observe | MeepMcpAllow.Content => "observe,content",
        _ => permission.ToString().ToLowerInvariant(),
    };

    private static string Json<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.Serialize(value, type);
}

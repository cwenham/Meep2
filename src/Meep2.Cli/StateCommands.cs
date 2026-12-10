using System.Globalization;
using System.Text.Json;
using Meep2.Codec.State;
using Meep2.Daemon;
using Meep2.Plugins;

namespace Meep2.Cli;

/// <summary>
/// <c>meep state</c>: what a pipeline's saved state holds, and forgetting it (state-store.md). It asks the daemon, which
/// may need <c>meep.state.read</c> or <c>.write</c> for the pipeline; with no daemon running here and no
/// <c>MEEP_DAEMON</c>, it reads the files itself, as for a pipeline <c>meep run --state</c> ran.
/// </summary>
internal static class StateCommands
{
    public const string Usage = """
        Usage:
          meep state show <pipeline> [--json]   Show each module's saved state: its containers, how many entries
                                                and bytes each holds, and when it last changed. --json writes it
                                                all as JSON, entries included.
          meep state clear <pipeline> [--module <number or verb>]
                                                Forget a pipeline's saved state, or one module's. A pipeline the
                                                daemon is running is stopped, cleared and started again.
        """;

    /// <summary>Runs <c>meep state</c> with what followed it.</summary>
    public static async Task<int> RunAsync(string[] args, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var json = args.Contains("--json");
        var at = Array.IndexOf(args, "--module");
        var module = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        var words = args.Where((word, i) => word != "--json" && (at < 0 || (i != at && i != at + 1))).ToArray();
        switch (words)
        {
            case ["show", var name] when module is null && at < 0:
                return await ShowAsync(name, json, plugins, output, error, cancellationToken).ConfigureAwait(false);
            case ["clear", var name] when !json && (at < 0 || module is not null):
                return await ClearAsync(name, module, plugins, output, error, cancellationToken).ConfigureAwait(false);
            default:
                await error.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    private static async Task<int> ShowAsync(string name, bool json, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var detail = await AskAsync(
            plugins,
            client => client.StateAsync(name, json, cancellationToken),
            () => Directory.Exists(Folder(plugins, name))
                ? StateReports.Read(Folder(plugins, name), name, running: false, json)
                : throw new DaemonException(404, $"There's no saved state for a pipeline called {name}."),
            error).ConfigureAwait(false);
        if (detail is null)
            return 1;
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(detail, DaemonJson.Default.StateDetail)).ConfigureAwait(false);
            return 0;
        }
        await output.WriteLineAsync(Describe(detail)).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ClearAsync(string name, string? module, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var cleared = await AskAsync(
            plugins,
            client => client.ClearStateAsync(name, module, cancellationToken),
            () => new StateCleared(name, StateReports.Clear(Folder(plugins, name), module), false),
            error).ConfigureAwait(false);
        if (cleared is null)
            return 1;
        var what = cleared.Forgotten.Count > 0 ? string.Join(", ", cleared.Forgotten) : module is null ? $"{name}'s state" : $"nothing: module {module} had none saved";
        await output.WriteLineAsync($"Forgot {what}.{(cleared.Restarted ? $" {name} was started again." : "")}").ConfigureAwait(false);
        return 0;
    }

    // Asks the daemon; if none is running here and MEEP_DAEMON doesn't name one, does it here. Null, having said why, if it failed.
    private static async Task<T?> AskAsync<T>(PluginOptions plugins, Func<DaemonClient, Task<T>> ask, Func<T> here, TextWriter error)
        where T : class
    {
        try
        {
            try
            {
                using var client = new DaemonClient(DaemonConnection.FromEnvironment(plugins.Home));
                return await ask(client).ConfigureAwait(false);
            }
            catch (DaemonException exception) when (exception.Status == 0 && Environment.GetEnvironmentVariable("MEEP_DAEMON") is null)
            {
                return here();
            }
        }
        catch (DaemonException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            foreach (var detail in exception.Details)
                await error.WriteLineAsync(detail).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return null;
        }
    }

    private static string Folder(PluginOptions plugins, string name) => StateFolder.For(plugins.Home, name);

    // A line for each container, under a line for the pipeline.
    internal static string Describe(StateDetail detail)
    {
        var text = new System.Text.StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{detail.Pipeline}{(detail.Running ? " (running)" : "")}: {detail.Folder}");
        if (detail.Snapshot is { } snapshot)
            text.Append(CultureInfo.InvariantCulture, $", snapshot {snapshot:yyyy-MM-dd HH:mm:ss}Z");
        text.AppendLine();
        if (detail.Standby is { } standby)
            text.AppendLine(RaftCommands.DescribeStandby(standby).TrimStart());
        if (detail.Merging is { } merging)
            text.AppendLine(RaftCommands.DescribeMerging(merging).TrimStart());
        foreach (var notice in detail.Notices)
            text.AppendLine(CultureInfo.InvariantCulture, $"  {notice}");
        if (detail.Containers.Count == 0)
            text.AppendLine("  Nothing is saved.");
        foreach (var c in detail.Containers)
        {
            var module = $"{c.Verb}{(c.Inflection is null ? "" : "." + c.Inflection)} #{c.Module}";
            text.Append(CultureInfo.InvariantCulture, $"  {module,-24} {c.Name,-12} {c.Count,8:N0} {(c.Count == 1 ? "entry" : "entries"),-7} {Size(c.Bytes),10}  v{c.Version}  changed {c.Changed:yyyy-MM-dd HH:mm:ss}Z");
            if (c.Kind is "counters" or "latest")
            {
                text.Append(CultureInfo.InvariantCulture, $"  {c.Kind}");
                if (c.Writers is { } writers)
                    text.Append(CultureInfo.InvariantCulture, $", {writers} {(writers == 1 ? "daemon" : "daemons")} wrote");
                if (c.Tombstones is > 0)
                    text.Append(CultureInfo.InvariantCulture, $", {c.Tombstones:N0} removed");
                if (c.OwnedHere is { } owned)
                    text.Append(CultureInfo.InvariantCulture, $", {owned:N0} owned here");
            }
            else if (c.Kind is not null && detail.Merging is not null)
            {
                text.Append(CultureInfo.InvariantCulture, $"  {c.Kind}, kept here");
            }
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
    };
}

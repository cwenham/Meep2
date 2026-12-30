using Meep2.Meeplang.Editing;
using Meep2.Meeplang.Syntax;
using Meep2.Plugins;
using Meep2.Shared;

namespace Meep2.Cli;

/// <summary>
/// <c>meep check</c>: loads pipeline files without running them, says what's wrong with each as the editor would, and
/// what its modules' parameters mean where they say, such as the next times an Interval's schedule ticks
/// (interval-calendar.md, Q745). With <c>--verbose</c>, how sensitive the messages at each module can be (sensitivity.md,
/// Q858).
/// </summary>
internal static class CheckCommand
{
    public const string Usage = "meep check takes one or more pipeline files, and --verbose for how sensitive the messages at each module can be.";

    /// <summary>Checks each file; 1 if any has errors, 2 if a file can't be read, else 0.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, PluginOptions plugins, TextWriter output, CancellationToken cancellationToken)
    {
        var verbose = arguments.Contains("--verbose");
        var files = arguments.Where(a => a != "--verbose").ToList();
        if (files.Count == 0)
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }
        using var workspace = new LspWorkspace(plugins with { Offline = true });
        var code = 0;
        foreach (var file in files)
        {
            var path = Path.GetFullPath(HomeFolder.Expand(file));
            if (!File.Exists(path))
            {
                await output.WriteLineAsync($"{file}: there's no such file.").ConfigureAwait(false);
                code = 2;
                continue;
            }
            var (problems, shape) = await LoadAsync(workspace, path, cancellationToken).ConfigureAwait(false);
            foreach (var problem in problems)
                await output.WriteLineAsync(problem.ToString()).ConfigureAwait(false);
            if (problems.Any(p => p.IsError))
            {
                code = Math.Max(code, 1);
                continue;
            }
            var said = false;
            foreach (var module in shape?.Modules.Where(m => m.CopyOf is null) ?? [])
            {
                var extent = module.Syntax.Written.Extent;
                IEnumerable<string> notes = module.Notes(shape!.Describing(TimeProvider.System));
                if (verbose)
                    notes = notes.Append(module.Levels.ToString());
                foreach (var note in notes)
                {
                    await output.WriteLineAsync($"{extent.File ?? path}({extent.StartLine}): {module.Info}: {note}").ConfigureAwait(false);
                    said = true;
                }
            }
            if (!said && problems.Count == 0)
                await output.WriteLineAsync($"{file}: loads.").ConfigureAwait(false);
        }
        return code;
    }

    // The file parsed and loaded with the verbs it can use, offline, as meep lsp loads it.
    private static async Task<(IReadOnlyList<Diagnostic> Problems, PipelineShape? Shape)> LoadAsync(LspWorkspace workspace, string path, CancellationToken cancellationToken)
    {
        var syntax = workspace.Parse(path, await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        if (syntax.HasErrors)
            return (syntax.Diagnostics, null);
        var (registry, problems) = await workspace.RegistryForAsync(path, syntax, cancellationToken).ConfigureAwait(false);
        if (registry is null)
            return (problems, null);
        var update = workspace.NewDraft().Update(syntax, registry);
        return ([.. problems, .. update.Diagnostics], update.Shape);
    }
}

using System.Text.Json;
using Meep2.SDK.State;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>What Learn, Classify and Forget share.</summary>
internal static class Trees
{
    public static string CheckName(string name, string verb) =>
        !string.IsNullOrWhiteSpace(name) && name != BayesTree.SharedPrefix
            ? name
            : throw new ArgumentException($"{verb} needs the name of a classification tree.", nameof(name));

    /// <summary>The file a tree is kept in: <paramref name="file"/>, or its place in <c>~/.meep/trees</c>.</summary>
    public static string PathOf(string name, string? file, ModuleContext context) =>
        file is not null ? Paths.Expand(file) : BayesTree.PathFor(context.PipelineName, name);

    /// <summary>
    /// Refuses <paramref name="message"/> unless it may read the tree's file, when it's one <c>file=</c> names, and
    /// write it, when the module saves it (<c>meep.files.read</c>, <c>meep.files.write</c>). A tree in its place in
    /// <c>~/.meep/trees</c> needs neither: it's Meep's own (Q314, Q321).
    /// </summary>
    public static void Demand(string name, string? file, bool saves, Message message, ModuleContext context)
    {
        if (file is null)
            return;
        var path = PathOf(name, file, context);
        if (file is not null)
            context.DemandFile(MeepPermissions.FilesRead, message, path, writtenInFull: true);
        if (saves)
            context.DemandFile(MeepPermissions.FilesWrite, message, path, writtenInFull: true);
    }

    /// <summary>
    /// The module's tree, held from the first time it's needed until the module is disposed, or null after emitting an
    /// error. <paramref name="saves"/> says whether the module saves the tree, so it's saved when the last lets go.
    /// </summary>
    public static BayesTree? Open(ref BayesTree.TreeHold? hold, string name, string? file, bool saves, ModuleContext context)
    {
        if (hold is not null)
            return hold.Tree;
        if (context.State is { Merges: true, Pipeline: { } shared })
            return Merged(ref hold, name, file, shared, context);
        var path = PathOf(name, file, context);
        try
        {
            return (hold = BayesTree.Hold(path, saves)).Tree;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            context.EmitError($"Couldn't load tree \"{name}\" from {path}: {exception.Message}", exception);
            return null;
        }
    }

    /// <summary>
    /// Opens the module's tree as it starts, in a merged pipeline, so what other daemons learned is merged into it from
    /// the start (merging.md, Q597). Elsewhere, and for a tree it can't merge, the first message opens it.
    /// </summary>
    public static ValueTask OpenAtStart(ref BayesTree.TreeHold? hold, string name, string? file, ModuleContext context)
    {
        if (hold is null && context.State is { Merges: true, Pipeline: { } shared } && file is null && !name.StartsWith(BayesTree.SharedPrefix, StringComparison.Ordinal))
            Merged(ref hold, name, file, shared, context);
        return ValueTask.CompletedTask;
    }

    // In a merged pipeline, the tree is kept in the pipeline's state as counters, which merge with the other daemons'
    // (merging.md, Q597). A tree file from before is taken in once, as this daemon's own counts.
    private static BayesTree? Merged(ref BayesTree.TreeHold? hold, string name, string? file, ModuleState shared, ModuleContext context)
    {
        if (name.StartsWith(BayesTree.SharedPrefix, StringComparison.Ordinal) || file is not null)
        {
            context.EmitError($"Tree \"{name}\" can't be {(file is not null ? "kept in a file of its own (file=)" : "shared with other pipelines (shared:)")} in a pipeline that says merge = on: its counts are kept in the pipeline's state, which merges with the other daemons'. Name it without {(file is not null ? "file=" : "shared:")}.");
            return null;
        }
        var counts = shared.Counters<string>("tree:" + name);
        var tree = BayesTree.Merged(counts, name);
        if (counts.Count == 0 && !counts.IsRestored && File.Exists(BayesTree.PathFor(context.PipelineName, name)) && FirstTime(counts))
        {
            var path = BayesTree.PathFor(context.PipelineName, name);
            try
            {
                var documents = tree.TakeIn(BayesTree.LoadFrom(path));
                context.Notice($"Tree \"{name}\" took in the {documents:N0} documents learned in {path} as this daemon's own counts, which now merge with the other daemons'. The file is left as it was; a copy of it taken in on another daemon too would count twice.", quotesMessages: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                context.EmitError($"Couldn't take in tree \"{name}\" from {path}: {exception.Message}", exception);
            }
        }
        return (hold = new BayesTree.TreeHold(tree)).Tree;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StateCounters<string>, object> s_takenIn = [];

    // Whether these counters are being filled from a file for the first time, so it's done once.
    private static bool FirstTime(StateCounters<string> counts)
    {
        lock (s_takenIn)
            return s_takenIn.TryAdd(counts, new object());
    }
}

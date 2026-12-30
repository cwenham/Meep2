using System.Runtime.CompilerServices;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// The classification tree a module names, as <see cref="Learn"/>, <see cref="Classify"/> and <see cref="Forget"/> each
/// do: finds it, checks that a message may use its file, and holds it from the first time it's needed until the module is
/// disposed.
/// </summary>
/// <param name="name">The tree's name.</param>
/// <param name="file">The file <c>file=</c> names, or null for its place in <c>~/.meep/trees</c>.</param>
internal sealed class TreeInUse(string name, string? file) : IAsyncDisposable
{
    // What the key that hashes trees' words is for, so that it's the same for every tree and pipeline on a vault.
    private const string WordsKey = "tree words";

    private static readonly ConditionalWeakTable<StateCounters<string>, object> s_takenIn = [];

    private BayesTree.TreeHold? _hold;

    /// <summary>Whether the module saves the tree, so it's also saved when the last to hold it lets go.</summary>
    public bool Saves { get; init; }

    /// <summary>
    /// Whether the module looks words up, or learns them, which takes the key they're hashed with. One that only forgets can
    /// do without, so a tree whose key is lost can be started afresh.
    /// </summary>
    public bool UsesWords { get; init; } = true;

    /// <summary>The name a pipeline gives a tree, if it can be one; otherwise throws, naming the verb.</summary>
    public static string CheckName(string name, string verb) =>
        !string.IsNullOrWhiteSpace(name) && name != BayesTree.SharedPrefix
            ? name
            : throw new ArgumentException($"{verb} needs the name of a classification tree.", nameof(name));

    /// <summary>
    /// Refuses <paramref name="message"/> unless it may read the tree's file, when it's one <c>file=</c> names, and
    /// write it, when the module saves it (<c>meep.files.read</c>, <c>meep.files.write</c>). A tree in its place in
    /// <c>~/.meep/trees</c> needs neither: it's Meep's own (Q314, Q321).
    /// </summary>
    public void Demand(Message message, ModuleContext context)
    {
        if (file is null)
            return;
        var path = PathIn(context);
        context.DemandFile(MeepPermissions.FilesRead, message, path, writtenInFull: true);
        if (Saves)
            context.DemandFile(MeepPermissions.FilesWrite, message, path, writtenInFull: true);
    }

    /// <summary>
    /// Opens the tree as the module starts, in a merged pipeline, so what other daemons learned is merged into it from
    /// the start (merging.md, Q597). Elsewhere, and for a tree it can't merge, the first message opens it.
    /// </summary>
    public void Start(ModuleContext context)
    {
        if (_hold is null && WhyNotMerged is null && context.State is { Merges: true, Pipeline: { } shared })
            OpenMerged(shared, context);
    }

    /// <summary>The tree, opened if it isn't yet, or null after emitting an error.</summary>
    public async ValueTask<BayesTree?> OpenAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (_hold is not null)
            return _hold.Tree;
        if (context.State is { Merges: true, Pipeline: { } shared })
            return OpenMerged(shared, context);

        var (hash, whyNoKey) = (WordHash.None, "");
        try
        {
            hash = WordHash.With(await context.OwnKeyAsync(WordsKey, cancellationToken).ConfigureAwait(false));
        }
        catch (SecretUnavailableException exception)
        {
            whyNoKey = exception.Message;
        }

        var path = PathIn(context);
        BayesTree.TreeHold hold;
        try
        {
            hold = BayesTree.Hold(path, Saves);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            context.EmitError($"Couldn't load tree \"{name}\" from {path}: {exception.Message}", exception);
            return null;
        }

        var kept = hold.Tree.KeepWords(hash);
        if (UsesWords && kept is WordsKept.NeedKey or WordsKept.NeedAnotherKey)
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            var why = kept == WordsKept.NeedAnotherKey ? "This machine's vault has another key, as when the tree came from another machine, or the vault was made again."
                : whyNoKey.Length > 0 ? $"The vault couldn't be opened: {whyNoKey}"
                : "There's no vault here now.";
            context.EmitError($"Couldn't use tree \"{name}\" from {path}: its words are hashed, with a key in the vault of the Meep that saved it. {why} The tree needs that vault back, or Forget \"{name}\" starts it afresh.");
            return null;
        }
        if (kept == WordsKept.HashedNow)
            context.Notice($"Tree \"{name}\" keeps its words hashed from now on, with a key in your vault, so {path} won't show them once it's next saved. An older copy of it still does.", quotesMessages: false);
        else if (whyNoKey.Length > 0 && Saves && UsesWords)
            context.Notice($"Tree \"{name}\" keeps the words it learns as they are, since the vault, which has the key for hashing them, couldn't be opened: {whyNoKey}", quotesMessages: false);
        return (_hold = hold).Tree;
    }

    /// <summary>
    /// Lets go of the tree, so it leaves memory once nothing else holds it (M2), saving what it has learned since it was
    /// last saved first, if the module saves it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_hold is not { } hold)
            return;
        if (Saves && hold.Tree.Unsaved > 0)
            await hold.Tree.SaveAsync().ConfigureAwait(false);
        await hold.DisposeAsync().ConfigureAwait(false);
    }

    // The file it's kept in.
    private string PathIn(ModuleContext context) =>
        file is not null ? Paths.Expand(file) : BayesTree.PathFor(context.PipelineName, name);

    // Why a merged pipeline can't keep it in its state, or null.
    private string? WhyNotMerged =>
        file is not null ? "can't be kept in a file of its own (file=)"
        : name.StartsWith(BayesTree.SharedPrefix, StringComparison.Ordinal) ? "can't be shared with other pipelines (shared:)"
        : null;

    // In a merged pipeline, the tree is kept in the pipeline's state as counters, which merge with the other daemons'
    // (merging.md, Q597). A tree file from before is taken in once, as this daemon's own counts.
    private BayesTree? OpenMerged(ModuleState shared, ModuleContext context)
    {
        if (WhyNotMerged is { } why)
        {
            context.EmitError($"Tree \"{name}\" {why} in a pipeline that says merge = on: its counts are kept in the pipeline's state, which merges with the other daemons'. Name it without {(file is not null ? "file=" : "shared:")}.");
            return null;
        }
        var counts = shared.Counters<string>("tree:" + name);
        var tree = BayesTree.Merged(counts, name);
        var path = BayesTree.PathFor(context.PipelineName, name);
        if (counts.Count == 0 && !counts.IsRestored && File.Exists(path) && FirstTime(counts))
            TakeIn(tree, path, context);
        return (_hold = new BayesTree.TreeHold(tree)).Tree;
    }

    // Takes what a tree's file had learned into a merged tree.
    private void TakeIn(BayesTree tree, string path, ModuleContext context)
    {
        try
        {
            var saved = BayesTree.LoadFrom(path);
            if (saved.IsHashed)
            {
                context.EmitError($"Couldn't take in tree \"{name}\" from {path}: its words are hashed with this machine's own key, and a merged tree keeps them as they are, since the other daemons have other keys. It starts with nothing learned.");
                return;
            }
            var documents = tree.TakeIn(saved);
            context.Notice($"Tree \"{name}\" took in the {documents:N0} documents learned in {path} as this daemon's own counts, which now merge with the other daemons'. The file is left as it was; a copy of it taken in on another daemon too would count twice.", quotesMessages: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            context.EmitError($"Couldn't take in tree \"{name}\" from {path}: {exception.Message}", exception);
        }
    }

    // Whether these counters are being filled from a file for the first time, so it's done once.
    private static bool FirstTime(StateCounters<string> counts)
    {
        lock (s_takenIn)
            return s_takenIn.TryAdd(counts, new object());
    }
}

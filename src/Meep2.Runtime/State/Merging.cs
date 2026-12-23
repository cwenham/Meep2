using Meep2.SDK.State;

namespace Meep2.Runtime;

/// <summary>
/// Where merged pipelines merge (merging.md): the daemon's Raft group, whose members running the same pipeline pull
/// each other's state and merge it, and whose voters own its keys.
/// </summary>
public interface IMergeGroup
{
    /// <summary>
    /// Starts merging a pipeline that has just opened its state: the group pulls from the other members running it
    /// and merges what it gets through <paramref name="pipeline"/>, and serves <see cref="MergedPipeline.Feed"/> to them.
    /// </summary>
    MergeMembership Join(MergedPipeline pipeline);

    /// <summary>Whom a merged pipeline merges with, for people, or null.</summary>
    string? Describe(string pipeline);
}

/// <summary>A merged pipeline's place in its group, while it runs. Disposing it stops merging.</summary>
public abstract class MergeMembership : IDisposable
{
    /// <summary>This daemon's ID, which its writes are made under.</summary>
    public abstract string Replica { get; }

    /// <summary>Which daemon acts on each key now (Q592, Q593).</summary>
    public abstract StateOwners Owners { get; }

    /// <summary>The daemon's hybrid clock, which every merged pipeline here shares (Q589).</summary>
    public abstract HybridClock Clock { get; }

    /// <inheritdoc/>
    public abstract void Dispose();
}

/// <summary>What a merged pipeline gives its group: its name, what it runs, its frames, and a way to merge others' in.</summary>
public sealed class MergedPipeline
{
    private readonly Pipeline _pipeline;

    internal MergedPipeline(Pipeline pipeline, State.PipelineStore store)
    {
        _pipeline = pipeline;
        Store = store;
    }

    internal State.PipelineStore Store { get; }

    /// <summary>The pipeline's name, which is the same on every member.</summary>
    public string Name => _pipeline.Name;

    /// <summary>
    /// A hash of the pipeline's text and the files it includes, as they are now: members merge only while they run the
    /// same text (Q599), and a live change makes it another.
    /// </summary>
    public string TextHash => Store.TextHash;

    /// <summary>The frames the pipeline's store writes, which other members pull.</summary>
    public StateFeed Feed => Store.Feed;

    /// <summary>
    /// Merges chunks another member wrote, each a container's changes, into the running containers, on each module's
    /// own turn. Chunks of containers that don't merge here are passed over. With <paramref name="whole"/>, the chunks
    /// are that member's whole state, so what's too old to have a tombstone there and isn't in it is forgotten (Q596).
    /// </summary>
    /// <param name="chunks">The chunks.</param>
    /// <param name="whole">Whether they're the member's whole state.</param>
    /// <param name="textHash">The <see cref="TextHash"/> of the text whose numbers the chunks name modules by.</param>
    /// <returns>How many entries were merged, or null if the pipeline runs another text now, so none could be.</returns>
    public Task<int?> MergeAsync(IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool whole, string textHash) => _pipeline.MergeAsync(chunks, whole, textHash);

    /// <summary>Says something about merging in the pipeline's notices.</summary>
    public void Notify(string text) => _pipeline.Notify(text);
}

/// <summary>A container of a running pipeline's state, as reports show it.</summary>
/// <param name="Module">The module's number, or 0 for state the pipeline's modules share.</param>
/// <param name="Verb">The module's verb, or <c>Pipeline</c>.</param>
/// <param name="Inflection">Its inflection, if any.</param>
/// <param name="Container">The container.</param>
/// <param name="Owners">Who acts on each of its keys.</param>
/// <param name="Merges">Whether it merges with other daemons' now.</param>
public sealed record LiveContainer(int Module, string Verb, string? Inflection, StateContainer Container, StateOwners Owners, bool Merges);

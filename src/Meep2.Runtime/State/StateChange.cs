using Meep2.Codec.State;
using Meep2.Runtime.Internal;

namespace Meep2.Runtime.State;

/// <summary>
/// What a live change does to the state its store holds for modules that haven't opened it: kept modules' follows them to
/// their new numbers, modules put back take up what was set aside from them, and the state of modules taken out is set
/// aside (changed.md, Q796).
/// </summary>
internal sealed class StateChange
{
    private readonly PipelineStore _store;
    private readonly ChangePlan _plan;
    private readonly PipelineOptions _before;
    private readonly PipelineOptions _next;
    private readonly IReadOnlyList<StateReturn> _returning;
    private readonly IReadOnlyList<(ContainerId Id, byte[] Chunk, bool Whole)> _held = [];

    /// <summary>
    /// Gives each module the change leaves its own saved state, before new modules are made, so none looks for it by a
    /// number that means another module by then. Nothing else is changed until <see cref="Complete"/>.
    /// </summary>
    /// <param name="store">The pipeline's store.</param>
    /// <param name="plan">What the change does to the modules.</param>
    /// <param name="before">The pipeline's options before the change, with the text it had.</param>
    /// <param name="next">Its options after it.</param>
    public StateChange(PipelineStore store, ChangePlan plan, PipelineOptions before, PipelineOptions next)
    {
        (_store, _plan, _before, _next) = (store, plan, before, next);
        var added = plan.Added.Select(info => info.Number).ToHashSet();
        if (store.HashOf(next) != store.TextHash)
            _held = store.TakeAllHeld();
        lock (store.Unclaimed)
        {
            _returning = next.State?.Match is { } match ? store.Saved.Aside.Returning(match, added.Contains, Now) : [];
            foreach (var kept in plan.Updates)
                kept.Node.Unopened = Of(kept.Node);
            foreach (var (old, replacement) in plan.Replacements)
                replacement.Unopened = Of(old);
            foreach (var node in plan.Created.Where(n => n.Unopened is null))
                node.Unopened = _returning.Where(r => r.Number == node.Info.Number).ToDictionary(r => (r.Was.Inflection, r.Was.Name), r => r.Container);
        }
    }

    private DateTime Now => _store.Clock.GetUtcNow().UtcDateTime;

    private Dictionary<(string?, string), SavedContainer> Of(Node node) =>
        _store.Saved.Containers.Where(c => c.Key.Number == node.Info.Number).ToDictionary(c => (c.Key.Inflection, c.Key.Name), c => c.Value);

    /// <summary>The change couldn't be made: the modules that stay look for their state where they did.</summary>
    public void Undo()
    {
        lock (_store.Unclaimed)
        {
            foreach (var kept in _plan.Updates)
            {
                // What it opened meanwhile isn't waiting any more.
                foreach (var id in _store.Saved.Containers.Keys.Where(id => id.Number == kept.Node.Info.Number && !kept.Node.Unopened!.ContainsKey((id.Inflection, id.Name))).ToList())
                    _store.Saved.Containers.Remove(id);
                kept.Node.Unopened = null;
            }
        }
        foreach (var (id, chunk, whole) in _held)
            _store.Hold(id, chunk, whole);
    }

    /// <summary>
    /// The change is made, and <paramref name="removed"/> have finished: what's still unopened goes under the modules'
    /// new numbers, and what the modules that went held is set aside, unless others took their place.
    /// </summary>
    public void Complete(IReadOnlyList<Node> removed)
    {
        var notes = new List<string>();
        lock (_store.Unclaimed)
        {
            var saved = _store.Saved;
            var keep = _next.State?.KeepRemoved ?? _store.Settings.KeepRemoved;
            if (_before.Text is { } text && keep > TimeSpan.Zero)
            {
                var gone = new SetAside(new StateOrigin(text, _before.State?.Includes ?? _store.Settings.Includes, Now, keep));
                foreach (var node in removed.Where(n => !_plan.ReplacedOld.Contains(n)))
                {
                    foreach (var (id, container) in LastState(node).Where(c => c.Container.Count > 0))
                    {
                        container.Local = node.Spec.Options.State == StateKeeping.Local;
                        gone.Containers[id] = container;
                        notes.Add(SetAsideStates.Note(id, keep));
                    }
                }
                saved.Aside.Add(gone);
            }
            foreach (var returned in _returning)
            {
                saved.Aside.Take(returned);
                notes.Add(SetAsideStates.Note(returned));
            }

            var shared = saved.Containers.Where(c => c.Key.Number == SavedModuleState.SharedNumber).ToList();
            saved.Containers.Clear();
            foreach (var (id, container) in shared)
                saved.Containers[id] = container;
            foreach (var node in _plan.Nodes)
            {
                foreach (var ((inflection, name), container) in node.Unopened ?? [])
                    saved.Containers[new ContainerId(node.Info.Number, node.Info.Verb, inflection, name)] = container;
                node.Unopened = null;
            }
        }
        foreach (var note in notes)
            _store.Notify($"State: {note}.");
    }

    // What a module that went held as it finished, and what was saved for it that it never opened.
    private IEnumerable<(ContainerId Id, SavedContainer Container)> LastState(Node node) =>
        (node.LastState ?? []).Select(chunk => (StateFrames.IdOf(chunk), SavedContainer.Read(chunk, _store.BuildOptions)))
            .Concat(_store.Saved.Containers.Where(c => c.Key.Number == node.Info.Number).Select(c => (c.Key, c.Value)));
}

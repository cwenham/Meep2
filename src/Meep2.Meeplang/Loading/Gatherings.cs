using Meep2.Meeplang.Parsing;
using Meep2.Runtime;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// The modules that gather back what came from another's messages, as <c>Batch by fam.Chat</c> does (gather.md), and
/// the modules they name. <see cref="Mark"/> makes each named module's messages count what's made from them, once the
/// parameters are bound; <see cref="CheckDaemons"/> warns, once the pipeline is wired, where pieces cross to another
/// daemon, which the count can't follow (Q670).
/// </summary>
internal sealed class Gatherings(IReadOnlyList<LoadNode> ordered, Diagnostics diagnostics)
{
    // Each module with a parameter of type OriginReference, with what that parameter names.
    private readonly List<(LoadNode Gatherer, OriginReference By)> _gatherers = [];

    /// <summary>Marks the modules a parameter of type <see cref="OriginReference"/> names (<see cref="NodeOptions.Gathered"/>).</summary>
    public void Mark()
    {
        foreach (var node in ordered)
        {
            foreach (var by in node.Candidates.Select(c => c.Parameters.Value).SelectMany(References).Distinct())
                _gatherers.Add((node, by));
        }
        foreach (var node in ordered.Where(n => _gatherers.Any(g => Names(g.By, n))))
            node.Options = node.Options with { Gathered = true };
    }

    /// <summary>
    /// Warns of a gathering module that pieces could reach through another daemon: below a <c>Send "meep://…"</c>
    /// under the module it names, or a <c>Listen "meep://…"</c>, where what comes back isn't counted as from that
    /// module, so the batch can go without it or be refused.
    /// </summary>
    public void CheckDaemons()
    {
        foreach (var (gatherer, by) in _gatherers)
        {
            var above = Above(gatherer);
            var crossing = above.FirstOrDefault(n => Is(n, "Listen") || Is(n, "Send") && above.Any(x => Names(by, x) && Above(n).Contains(x)));
            if (crossing is null)
                continue;
            diagnostics.Warning(
                $"{gatherer.Syntax.Verb} by {by} can't count what goes to another daemon and comes back, as through {crossing.Syntax.Verb} on line {crossing.Syntax.VerbSpan.Line}: " +
                $"the batch could go without it. Gather on the daemon where the pieces end up.",
                gatherer.Syntax.VerbSpan);
        }
    }

    private static IEnumerable<OriginReference> References(object? parameters) =>
        parameters is null
            ? []
            : parameters.GetType().GetProperties()
                .Where(p => p.PropertyType == typeof(OriginReference))
                .Select(p => p.GetValue(parameters))
                .OfType<OriginReference>();

    // Whether a module is the one a reference names: by its as name, or its verb or inflection if it has none, as
    // ModuleInfo.IsCalled finds it at run time.
    private static bool Names(OriginReference by, LoadNode node) =>
        node.Syntax.Name is { } name
            ? name == by.Module
            : node.Syntax.Verb == by.Module || node.Syntax.Inflection == by.Module;

    // Whether a module may be a meep:// one of a verb, which another daemon's messages come through.
    private static bool Is(LoadNode node, string verb) =>
        node.Candidates.Any(c => c.Registration.Plugin is null && c.Registration.Verb == verb && c.Registration.Inflection == "Meep");

    // Every module a message can come through on its way to this one.
    private static HashSet<LoadNode> Above(LoadNode node)
    {
        var seen = new HashSet<LoadNode>();
        var todo = new Stack<LoadNode>(node.Upstream);
        while (todo.TryPop(out var next))
        {
            if (seen.Add(next))
            {
                foreach (var up in next.Upstream)
                    todo.Push(up);
            }
        }
        return seen;
    }
}

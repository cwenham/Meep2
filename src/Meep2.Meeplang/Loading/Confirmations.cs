using Meep2.Meeplang.Parsing;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// The modules that wait for the passthrough modules above them to finish with each message, as <c>Confirm</c> waits
/// for a <c>Send</c> (<see cref="WaitsForSendsAttribute"/>, Q685), once the pipeline is wired. <see cref="Mark"/> makes
/// each passthrough module above one give its messages receipts, and warns of a waiting module with none above it.
/// </summary>
internal sealed class Confirmations(IReadOnlyList<LoadNode> ordered, Diagnostics diagnostics)
{
    /// <summary>Marks the passthrough modules above each waiting module (<see cref="Runtime.NodeOptions.Receipted"/>).</summary>
    public void Mark()
    {
        foreach (var waiter in ordered.Where(Waits))
        {
            var senders = Above(waiter).Where(n => n.Candidates.Any(c => c.Registration.IsPassthrough)).ToList();
            if (senders.Count == 0)
            {
                diagnostics.Warning(
                    $"{waiter.Syntax.Verb} waits for the Send (or other passthrough module) above it to finish with each message, but there's none above it, so it has nothing to wait for. " +
                    "Indent it under the Send it confirms.",
                    waiter.Syntax.VerbSpan);
                continue;
            }
            foreach (var sender in senders)
                sender.Options = sender.Options with { Receipted = true };
        }
    }

    private static bool Waits(LoadNode node) =>
        node.Candidates.Any(c => c.Registration.ModuleType.IsDefined(typeof(WaitsForSendsAttribute), inherit: false));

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

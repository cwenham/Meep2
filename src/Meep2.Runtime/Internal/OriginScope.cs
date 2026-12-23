using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Runtime.Internal;

/// <summary>
/// Counts what's made from a message whose descendants are gathered back further down, as <c>Batch by fam.X</c> gathers
/// them (gather.md), and tells the modules waiting on it once none is left in flight. A gathering module stops counting
/// what it keeps (<see cref="SDK.Modules.ModuleContext.KeepUntilDone"/>), so the count reaches zero with them held.
/// </summary>
internal sealed class OriginScope(Message origin) : TrackingScope
{
    private readonly List<Action<MessageOutcome>> _waiting = [];
    private bool _finished;
    private MessageOutcome _outcome;

    /// <summary>The message whose descendants it counts.</summary>
    public Message Origin { get; } = origin;

    /// <summary>The scope a message carries for <paramref name="origin"/>, or null if it carries none.</summary>
    public static OriginScope? In(Message message, Message origin)
    {
        foreach (var scope in message.Tracking)
        {
            if (scope is OriginScope found && ReferenceEquals(found.Origin, origin))
                return found;
        }
        return null;
    }

    /// <summary>Calls <paramref name="done"/> once nothing made from the origin is left in flight, or now if nothing is, with how it all fared.</summary>
    public void WhenFinished(Action<MessageOutcome> done)
    {
        lock (_waiting)
        {
            if (!_finished)
            {
                _waiting.Add(done);
                return;
            }
        }
        done(_outcome);
    }

    protected override void OnFinished(MessageOutcome outcome)
    {
        Action<MessageOutcome>[] waiting;
        lock (_waiting)
        {
            _finished = true;
            _outcome = outcome;
            waiting = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var done in waiting)
            done(outcome);
    }
}

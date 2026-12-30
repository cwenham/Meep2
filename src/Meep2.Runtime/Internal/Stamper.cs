using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime.Internal;

/// <summary>
/// Finishes a new message as it's emitted: records its emitter, gives it a parent if it has none, and works out its
/// expiry, tracking and sensitivity from its parents.
/// </summary>
internal static class Stamper
{
    /// <param name="message">The message being emitted.</param>
    /// <param name="stamping">Who emitted it, and what it inherits from its parents.</param>
    /// <param name="created">Collects tracking scopes made for new errors. The caller releases them after delivery.</param>
    public static void Stamp(Message message, Stamping stamping, ref List<TrackingScope>? created) =>
        Stamp(message, stamping, isParent: false, ref created);

    private static void Stamp(Message message, Stamping stamping, bool isParent, ref List<TrackingScope>? created)
    {
        // A message that's been emitted before is passed on as it is.
        if (message.IsStamped)
            return;

        var (emitter, from, defaultParent, pipeline, inheritance) = stamping;
        var clock = pipeline.Options.Time;

        // On a clock of its own, as in a replay, a message is made at the pipeline's time unless its module said when (Q433).
        if (!message.CreatedGiven && !ReferenceEquals(clock, TimeProvider.System))
            message.Restamp(clock.GetUtcNow().UtcDateTime);

        // A new message with no parent of its own descends from the one being handled, or, from a source or from
        // outside the pipeline, such as a connection's reply, from the pipeline's own credential (Q252).
        var sensitivity = SensitivityLevels.Said(message.Sensitivity, emitter.Sensitivity);
        if (message.Parents.Count == 0)
        {
            // Nothing says what a module made it from, so it may be from anything the module has taken.
            if (defaultParent is null)
                sensitivity = SensitivityLevels.Highest(sensitivity, from.HighestTaken);
            message.SetParents(new Parents(defaultParent ?? pipeline.Credential));
        }

        // Deadlines are on the pipeline's clock (Q388). One a module set on another clock keeps its time left.
        var expires = message.ExpiresOn(clock);
        var tracking = TrackingScopes.None;
        foreach (var parent in message.Parents)
        {
            // A parent the module made but didn't emit, such as an intermediate copy, is stamped first.
            Stamp(parent, stamping, isParent: true, ref created);

            // It's at least as sensitive as everything it's made from, whatever it's made for (Q837).
            sensitivity = SensitivityLevels.Highest(sensitivity, parent.Sensitivity);

            // A message made later from ones that have finished takes only their lineage (EmitLater).
            if (inheritance == Inheritance.LineageOnly)
                continue;
            expires = Deadline.Earliest(expires, parent.ExpiresOn(clock));
            tracking = tracking.Union(parent.Tracking);
        }

        // @expires replaces what the message would inherit. A source's own messages get the pipeline's default. What
        // proved a connection gets neither: every message from the connection descends from it, and each one's time
        // starts when it arrives, not when the first did. A deadline it has or inherits still counts.
        var provesConnection = isParent && message is ConnectionProof or Certificate { ProvenByTls: true };
        if (!provesConnection)
        {
            if (from.Options.Expires is { } lifetime)
                expires = lifetime == Timeout.InfiniteTimeSpan ? 0 : Deadline.After(lifetime, clock).Timestamp;
            else if (expires == 0 && from is SourceNode && pipeline.Options.Expires is { } defaultLifetime)
                expires = Deadline.After(defaultLifetime, clock).Timestamp;
        }

        if (message is ErrorMessage error)
        {
            // What it was made from didn't go as it should, even if something handles the error (Q695).
            tracking.Flag(MessageOutcome.Errored);

            // Every error is tracked, so the runtime can tell whether anything handled it.
            var scope = new ErrorScope(error, pipeline);
            (created ??= []).Add(scope);
            tracking = tracking.Prepend(scope);
        }

        message.ExpiresTimestamp = expires;
        message.ExpiresClock = clock;
        message.Tracking = tracking;

        // @lower says how sensitive what the module makes is, but not a copy it made on the way and didn't emit.
        message.SetSensitivity(isParent ? sensitivity : pipeline.Lowering.Of(from, message, sensitivity));

        // Receipts of the passthrough modules its parents went through, for a Confirm below (Q685).
        if (inheritance == Inheritance.All)
            message.ReceiptsValue = SendReceipt.Inherit(message.Parents);
        message.EmittedBy = emitter;
    }

    /// <summary>Finishes a message sent in from outside, as a test: it keeps its own expiry, and an error is tracked.</summary>
    public static void StampInjected(Message message, Pipeline pipeline, ref List<TrackingScope>? created)
    {
        if (message is ErrorMessage error)
        {
            var scope = new ErrorScope(error, pipeline);
            (created ??= []).Add(scope);
            message.Tracking = new TrackingScopes(scope);
        }
        message.EmittedBy = Pipeline.Injector;
    }
}

/// <summary>What a new message inherits from its parents as it's stamped.</summary>
internal enum Inheritance
{
    /// <summary>Their lineage, tracking (leases and outcomes) and deadlines: an ordinary emit.</summary>
    All,

    /// <summary>Their lineage only, for a message made later from messages that have finished (<see cref="Meep2.SDK.Modules.ModuleContext.EmitLater"/>).</summary>
    LineageOnly,
}

/// <summary>Who is emitting a new message, and what it inherits.</summary>
/// <param name="Emitter">The module, or the inflection of it, that emitted the message.</param>
/// <param name="From">The module's place in the pipeline, for its <c>@expires</c>.</param>
/// <param name="DefaultParent">
/// The parent for a new message that doesn't name its own: the message being handled, or null for the pipeline's own
/// credential.
/// </param>
/// <param name="Pipeline">The pipeline, for its default expiry and for tracking errors.</param>
/// <param name="Inheritance">What the message inherits from its parents.</param>
internal readonly record struct Stamping(ModuleInfo Emitter, Node From, Message? DefaultParent, Pipeline Pipeline, Inheritance Inheritance);

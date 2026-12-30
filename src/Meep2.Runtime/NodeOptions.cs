using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Runtime;

/// <summary>How the runtime treats one module in a pipeline. These are Meeplang's <c>@</c> modifiers.</summary>
public sealed record NodeOptions
{
    /// <summary>No overrides.</summary>
    public static NodeOptions Default { get; } = new();

    /// <summary>
    /// Whether the module's state is saved with the pipeline's (<c>@state</c>, Q423): <see cref="StateKeeping.Saved"/>
    /// unless the line says otherwise.
    /// </summary>
    public StateKeeping State { get; init; }

    /// <summary>
    /// How many messages can wait for this module before the oldest is dropped. Null uses the pipeline's size.
    /// Meeplang's <c>@buffer</c>.
    /// </summary>
    public int? BufferSize { get; init; }

    /// <summary>
    /// Whether its buffer never drops: when full, it holds what comes, and the modules above it wait for room before
    /// they take another message. For the modules below a replay (<see cref="SDK.Modules.LosslessAttribute"/>, Q447).
    /// </summary>
    public bool Lossless { get; init; }

    /// <summary>
    /// Whether what's made from each message it emits is gathered back further down, as <c>Batch by fam.X</c> does
    /// (gather.md): each of its messages then carries a scope that counts what's made from it.
    /// </summary>
    public bool Gathered { get; init; }

    /// <summary>
    /// Whether a module below waits for this passthrough module to finish with each message, as <c>Confirm</c> does
    /// (Q685): each message it takes is given a <see cref="SDK.Modules.SendReceipt"/> as it goes on downstream, settled
    /// once the module has handled it.
    /// </summary>
    public bool Receipted { get; init; }

    /// <summary>
    /// Lets messages the module can't handle skip it and carry on downstream, instead of stopping there.
    /// Meeplang's <c>@bypass</c>.
    /// </summary>
    public bool Bypass { get; init; }

    /// <summary>Whether the module receives error messages.</summary>
    public ErrorDelivery Errors { get; init; } = ErrorDelivery.Include;

    /// <summary>
    /// Narrows which message types the module receives. Messages of a type this returns false for skip the module
    /// and carry on downstream, as with <see cref="Bypass"/>. Meeplang uses it so that a module only receives
    /// messages its expressions can be worked out for. The answer for each type is remembered.
    /// </summary>
    public Func<Type, bool>? HandlesType { get; init; }

    /// <summary>
    /// Sets the expiry of the messages this module makes: they expire this long after they're made, instead of
    /// inheriting their parents' expiry. <see cref="Timeout.InfiniteTimeSpan"/> clears it, so they never expire.
    /// Null leaves expiry as inherited. Meeplang's <c>@expires=5s</c> and <c>@expires=none</c>.
    /// </summary>
    /// <remarks>A message the module passes on unchanged keeps its expiry.</remarks>
    public TimeSpan? Expires { get; init; }

    /// <summary>
    /// Lets expired messages reach the module, for cleaning up or looking into faults. The module's cancellation token
    /// then doesn't fire when a message expires. Meeplang's <c>@accept-expired</c>.
    /// </summary>
    public bool AcceptExpired { get; init; }

    /// <summary>The error policy for this module and the branch below it. Null uses the pipeline's. Meeplang's <c>@on-error</c>.</summary>
    public ErrorPolicy? ErrorPolicy { get; init; }

    /// <summary>
    /// The permissions a message needs to reach this module, all of them: every line of its family must pass through a
    /// verified credential holding each one, or it's refused with a <see cref="PermissionDenied"/> error, which
    /// follows the error policy (Q258, Q261). What the module's verb requires (<see cref="RequiresPermissionAttribute"/>)
    /// is needed as well. On a source, the pipeline must hold them for it to start. Meeplang's
    /// <c>@permission=Name</c>, which can be written more than once.
    /// </summary>
    public IReadOnlyList<PermissionName> Permissions { get; init; } = [];

    /// <summary>
    /// The kinds of proof a gate's credentials must have been verified with, any of them (Q299), so a bearer credential
    /// can't reach it; empty for any, bearer included. It applies to every permission the module needs, and to its
    /// checks in code (<see cref="SDK.Modules.ModuleContext.Demand"/>). Meeplang's <c>@proof=signed</c>, or
    /// <c>request</c>, <c>connection</c> or <c>tls</c> for one kind, which can be written more than once.
    /// </summary>
    public IReadOnlyList<Proof> Proofs { get; init; } = [];

    /// <summary>
    /// What the messages this module makes, and everything made from them, are trusted with of what was verified before
    /// them: only these permissions, each perhaps with a narrower scope, or none if it's empty. Null leaves them trusted
    /// with what they would be. Trusted with a permission, a message may choose a target for it, such as the file a
    /// <c>{msg…}</c> hole names, or the address a script fetches, and pass a gate on it; a target the pipeline wrote in
    /// full needs only that the pipeline holds it, so the message can trigger it without being trusted (Q372). A
    /// verification made after them, such as a <c>Verify</c> below the module, isn't narrowed, so a credential can vouch
    /// for them again, up to what it holds itself. It narrows every permission, Meep's own and those people define. The
    /// module's own work isn't narrowed, only what it emits. Meeplang's <c>@trust</c> (lineage-holds.md). Null for an
    /// inflection that brings in text from outside (<see cref="SDK.Modules.UntrustedAttribute"/>) narrows them to
    /// nothing, unless <see cref="TrustAll"/> is set.
    /// </summary>
    public IReadOnlyList<PermissionName>? Trust { get; init; }

    /// <summary>
    /// Whether the messages an inflection that brings in text from outside makes are trusted with everything verified
    /// before them, rather than nothing, as they would be by default (Q368). Meeplang's <c>@trust=all</c>. It can't be
    /// set with <see cref="Trust"/>.
    /// </summary>
    public bool TrustAll { get; init; }

    /// <summary>
    /// How sensitive the messages this module makes are, its errors included (sensitivity.md, Q838), or
    /// <see cref="Sensitivity.Unmarked"/> to leave it to the module and its verb. It only raises: a message made from a
    /// more sensitive one is as sensitive as that. Meeplang's <c>@sensitivity=compromising</c>.
    /// </summary>
    public Sensitivity Sensitivity { get; init; }

    /// <summary>
    /// The most sensitive the messages this module makes are, whatever they're made from, but not its errors, which may
    /// quote that (sensitivity.md, Q842); or <see cref="Sensitivity.Unmarked"/> to leave them as sensitive as it. The
    /// pipeline must hold <see cref="MeepPermissions.SensitivityLower"/> for the level it lowers from (Q844), and nothing
    /// lowers a grave message, or one that holds others (<see cref="HeldMessages"/>): what can't be lowered keeps its
    /// level, and the pipeline says so once. Meeplang's <c>@lower=benign</c>.
    /// </summary>
    public Sensitivity Lower { get; init; }

    /// <summary>
    /// How sensitive a message this module may let out of the pipeline, by writing or sending it: what's usual for where it
    /// goes, or exactly what the line says (sensitivity.md, Q848, Q859). Meeplang's <c>@clear=compromising</c>.
    /// </summary>
    public Clearance Clear { get; init; } = Clearance.Usual;

    /// <summary>
    /// The members of more sensitive ancestors that this module's expressions and templates may read (Q843). They're
    /// given it as they're compiled; the pipeline that has the module says whether it may. Meeplang's
    /// <c>@expose="fam.Transcript.project"</c>.
    /// </summary>
    public Exposures Exposed { get; init; } = Exposures.None;

    /// <summary>
    /// What the messages an inflection makes are trusted with of what was verified before them: <see cref="Trust"/> if
    /// it's set, nothing for one that brings in text from outside, unless <see cref="TrustAll"/> is set, and otherwise
    /// null, for everything.
    /// </summary>
    /// <param name="untrusted">Whether the inflection brings in text from outside (<see cref="SDK.Modules.UntrustedAttribute"/>).</param>
    public IReadOnlyList<PermissionName>? TrustFor(bool untrusted) => TrustAll ? null : Trust ?? (untrusted ? [] : null);
}

/// <summary>Whether a module's state is saved with its pipeline's (<c>@state</c>, Q423).</summary>
public enum StateKeeping
{
    /// <summary>Saved when the pipeline's state is saved.</summary>
    Saved,

    /// <summary>Saved, but never sent to another daemon (<c>@state=local</c>): the same as saved until standby daemons come.</summary>
    Local,

    /// <summary>Not saved: forgotten when the pipeline restarts (<c>@state=none</c>).</summary>
    None,
}

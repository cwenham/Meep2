using System.Diagnostics;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime.Verifying;

/// <summary>
/// Whether the credentials verified among a message's ancestors meet a permission (Q257): every line of the message's
/// family, from it back to a message with no parents, passes through a genuine verification of a credential that
/// passed, hasn't expired, and holds the permission, conferred by an authority the permission allows, and holds every
/// permission it requires in the same way (Q261). <c>Verify.Permission</c> asks this ahead of time, and gates ask it
/// before delivering.
/// </summary>
/// <remarks>
/// <para>
/// A verification made before the trust store last took something away (its <see cref="TrustStore.RevocationVersion"/>
/// has moved on) is looked at again: its credential and grants are checked for revocation, and its authorities are
/// looked up in the store as it is now (Q259).
/// </para>
/// <para>
/// The pipeline's own verification (<see cref="VerificationKind.Pipeline"/>, Q252), at the top of every line from a
/// source, counts for Meep's own permissions only; for any other, it's passed by as a message that isn't a verified
/// credential. It's judged by what the pipeline holds now, not by what it held when the message was made: a live change
/// to <c>#holds</c> gives the pipeline another verification, and that one stands in for every one before it, wherever a
/// line ends at one (Q811).
/// </para>
/// <para>
/// For a requirement that can be kept (<see cref="Requirement.Kept"/>), answers are kept on the messages the walk
/// starts from, joins at and verifies at (<see cref="GateAnswers"/>), so another gate needing the same requirement,
/// for the same message or one made from it, stops there rather than walking on.
/// </para>
/// <para>
/// A message made by a module with <c>@trust</c> (<see cref="ModuleInfo.Trust"/>) narrows every verification above it
/// on its line: past it, they hold only what that <c>@trust</c> lists (lineage-holds.md), for a gate or a target a
/// message chose, but not for a target the pipeline wrote in full (<see cref="Requirement.Narrowed"/>, Q372). A verification below it isn't
/// narrowed, so a credential verified after untrusted text can vouch for it again. Since a narrowing only takes away, a
/// walk under one trusts a no kept on a message but not a yes, and keeps a yes but not a no.
/// </para>
/// </remarks>
/// <param name="store">The trust store as it is now, or null if there's none.</param>
/// <param name="now">The moment grants are judged at, or null for now.</param>
/// <param name="own">The pipeline's own verification as it is now, or null to judge by the one a line ends at.</param>
internal sealed class PermissionLines(TrustStore? store, DateTime? now = null, VerifiedMessage? own = null)
{
    // The moment grants are judged at: the one given, or now, read only if a verification's grants are looked at.
    private DateTime? _now = now;

    // A family can't loop, since a message's parents are made before it; these only stop a walk running away.
    private const int MostSteps = 10_000_000;
    private const int MostJoins = 1_000;
    private int _steps;

    // Each joining message's answer, under the narrowing the walk reached it with, so a family that joins again isn't
    // walked twice: for a requirement that isn't kept on messages, and for any under a narrowing, whose answers can't
    // be kept on messages.
    private Dictionary<JoinKey, LineAnswer>? _joins;

    // The credentials that met the requirement, one for each line, while Holders is asking.
    private List<Credential>? _holders;

    /// <summary>Whether a genuine verification of a credential is among <paramref name="message"/>'s ancestors, or is it.</summary>
    public static bool HasCredentials(Message message) =>
        Ancestry.Of(message).Any(m => m is VerifiedMessage { IsGenuine: true, Kind: VerificationKind.Credential });

    /// <summary>Why the credentials on <paramref name="message"/>'s lines don't meet <paramref name="permission"/>, or null if they do.</summary>
    public string? WhyNotMet(Message message, Permission permission)
    {
        ArgumentNullException.ThrowIfNull(permission);
        return WhyNotMet(message, new Requirement(permission));
    }

    /// <summary>Why the credentials on <paramref name="message"/>'s lines don't meet <paramref name="requirement"/>, or null if they do.</summary>
    public string? WhyNotMet(Message message, Requirement requirement)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(requirement);
        if (requirement.Problem is { } problem)
            return problem;
        _joins = null;
        _steps = 0;
        var answer = Line(message, requirement, 0);
        Finish(message, requirement, null, answer);
        return answer.WhyNot;
    }

    /// <summary>
    /// The credentials that meet <paramref name="requirement"/> on <paramref name="message"/>'s lines: for each line,
    /// the nearest verified credential that holds it, as a gate finds them, without a repeat. Empty if any line doesn't
    /// meet it. <c>Authorise</c> names them in a grant as who authorised it (Q301). Answers kept on messages are
    /// passed by, since they don't say who.
    /// </summary>
    public IReadOnlyList<Credential> Holders(Message message, Requirement requirement)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(requirement);
        if (requirement.Problem is not null || requirement.Kept)
            return [];
        _joins = null;
        _steps = 0;
        _holders = [];
        try
        {
            return Line(message, requirement, 0).WhyNot is null ? [.. _holders.Distinct<Credential>(ReferenceEqualityComparer.Instance)] : [];
        }
        finally
        {
            _holders = null;
        }
    }

    // One line, from a message up its single parents until an answer: one kept on a message, a verification that holds
    // the permission, a message with no parents, or a join, whose parents' lines are each walked in turn (the only
    // recursion, so a long family costs no stack). If the line fails, a verification on the way that doesn't hold the
    // permission gives the reason, the nearest to the message first, as it says best what's wrong. Each message made by
    // a module with @trust narrows the verifications above it: the narrowing a message is reached with is the ones
    // below it.
    private LineAnswer Line(Message message, Requirement requirement, int joins, Narrowing? narrowing = null)
    {
        string? nearest = null;
        var current = message;
        LineAnswer answer;
        while (true)
        {
            if (++_steps > MostSteps)
                return new LineAnswer("This message's family is too large to check.", 0);
            if (Known(current, requirement, narrowing) is { } known)
            {
                answer = known;
                break;
            }
            string? here = null;
            if (current is VerifiedMessage { IsGenuine: true } verified && verified.IsStamped && Counts(verified, requirement))
            {
                verified = AsItIsNow(verified);
                here = WhyNotHeld(verified, requirement.Permission.Name, requirement.Target, requirement.Permission.Authorities, requirement.Permission.Requires, [], narrowing)
                    ?? WhyNotProven(verified, requirement.Proofs);
                if (here is null)
                {
                    if (verified.Subject is Credential holder)
                        _holders?.Add(holder);
                    answer = Finish(current, requirement, narrowing, new LineAnswer(null, verified.ExpiresTimestamp, verified.ExpiresClock));
                    break;
                }
                nearest ??= here;
            }
            var above = requirement.Narrowed ? Narrowing.Past(current, narrowing) : null;
            var parents = current.Parents;
            if (parents.Count == 1)
            {
                current = parents[0];
                narrowing = above;
                continue;
            }
            if (parents.Count == 0)
            {
                answer = new LineAnswer(here ?? "Nothing on one of the lines of this message's family is a verified credential.", 0);
                break;
            }
            if (joins >= MostJoins)
                return new LineAnswer("This message's family joins too many times over to check.", 0);
            string? why = null;
            long until = 0;
            TimeProvider? clock = null;
            foreach (var parent in parents)
            {
                var line = Line(parent, requirement, joins + 1, above);
                if (line.WhyNot is { } not)
                {
                    why = here ?? not;
                    break;
                }
                // The lines' deadlines are on the pipeline's clock, the one clock a pipeline's messages are stamped on.
                until = Earliest(until, line.Until);
                clock ??= line.Clock;
            }
            answer = Finish(current, requirement, narrowing, new LineAnswer(why, why is null ? until : 0, clock));
            break;
        }
        return answer.WhyNot is not null && nearest is not null ? new LineAnswer(nearest, 0) : answer;
    }

    // The pipeline's own verification as it is now in place of one it had before a live change (Q811), or any other as it is.
    private VerifiedMessage AsItIsNow(VerifiedMessage verified) =>
        verified.Kind == VerificationKind.Pipeline ? own ?? verified : verified;

    // Whether a verification can hold the requirement: one of a credential, or the pipeline's own for Meep's permissions.
    private static bool Counts(VerifiedMessage verified, Requirement requirement) => verified.Kind switch
    {
        VerificationKind.Credential => true,
        VerificationKind.Pipeline => MeepPermissions.IsReserved(requirement.Permission.Name.Name),
        _ => false,
    };

    // A message's answer, as the walk reached it: kept on it, or found earlier in this walk. Under a narrowing, only this
    // walk's answer for the same narrowing will do, or a no kept on the message, which no narrowing can turn into a
    // yes; a yes kept on it may rest on what the narrowing takes away.
    private LineAnswer? Known(Message message, Requirement requirement, Narrowing? narrowing)
    {
        if (_joins is not null && _joins.TryGetValue(new JoinKey(message, narrowing), out var walked))
            return walked;
        if (!requirement.Kept)
            return null;
        var kept = GateAnswers.Find(message, requirement);
        return narrowing is null || kept is { WhyNot: not null } ? kept : null;
    }

    // Keeps an answer: on the message, for a requirement that's kept on messages, and for a join, in this walk. Under a
    // narrowing, only a yes is kept on the message, since it holds without the narrowing too; a no may not.
    private LineAnswer Finish(Message message, Requirement requirement, Narrowing? narrowing, LineAnswer answer)
    {
        if (requirement.Kept && (narrowing is null || answer.WhyNot is null))
            GateAnswers.Add(message, requirement, answer);
        if (message.Parents.Count > 1 && (!requirement.Kept || narrowing is not null))
            (_joins ??= [])[new JoinKey(message, narrowing)] = answer;
        return answer;
    }

    // The earlier of two deadlines on the pipeline's clock, 0 meaning none.
    private static long Earliest(long a, long b) => a == 0 ? b : b == 0 ? a : Math.Min(a, b);

    // Why a verification doesn't hold a permission (on target, if there is one), conferred by one of these authorities
    // (any, if none), with these requirements, or null if it does.
    // Past a narrowing (@trust), it holds only what each, from the verification down, lets the messages below hold.
    private string? WhyNotHeld(VerifiedMessage verified, PermissionName name, PermissionTarget? target, IReadOnlyList<string> authorities, IReadOnlyList<PermissionName> requires, HashSet<string> visiting, Narrowing? narrowing)
    {
        string who;
        List<Conferred> held;
        var pipeline = verified.Subject as PipelineCredential;
        if (pipeline is not null)
        {
            // The pipeline's own: Meep's permissions, conferred as the reserved authority "pipeline" (Q316), unless its
            // signer's key has been revoked since (Q318).
            who = PipelineCredentials.Who(pipeline);
            if (pipeline.KeyFingerprint is { } signer && store?.Revocations.WhyKeyRevoked(signer) is { } revoked)
                return $"{who} no longer counts: {revoked}";
            if (pipeline.StarterCredential is { } starter && store?.Revocations.WhyRevoked(starter) is { } starterRevoked)
                return $"{who} no longer counts: {pipeline.StartedBy}, who started it, has been revoked. {starterRevoked}";
            held = [.. verified.Permissions.Select(permission => new Conferred(permission, Permission.PipelineAuthority))];
        }
        else if (verified.Subject is Credential credential)
        {
            who = $"{credential.KeyId}'s credential";
            if (!verified.Success)
                return $"{who} didn't verify: {string.Join(" ", verified.Failures.Select(f => f.Reason))}";
            if (verified.Expires is { HasPassed: true })
                return $"The verification of {who} has expired.";
            if (store is null)
                return Trust.NoStore;
            var recheck = verified.RevocationVersion != store.RevocationVersion;
            if (recheck && store.Revocations.WhyRevoked(credential) is { } revoked)
                return revoked;
            held = Held(verified, credential, recheck);
        }
        else
        {
            return "A verification that says it's of a credential isn't of one.";
        }

        var matching = Matching(held, name, target);
        if (matching.Count == 0)
            return target is null ? $"{who} doesn't hold {name}." : $"{who} doesn't hold {name.Name} for {target}.";
        for (var step = narrowing; step is not null; step = step.Below)
        {
            held = Narrowed(held, step.Trusted);
            matching = Matching(held, name, target);
            if (matching.Count == 0)
                return $"{who} holds {name.Name}, but {step.Why}, so what's made from its messages {(target is null ? $"doesn't hold {name}" : $"can't choose {target} for {name.Name}")}{(step.ByDefault ? " unless its @trust lists it" : "")}.";
        }
        if (authorities.Count > 0 && !matching.Any(h => h.Authority is { } by && authorities.Contains(by, StringComparer.Ordinal)))
        {
            if (pipeline is not null)
                return $"{who} holds {name}, but only {string.Join(", ", authorities)} may confer it, and not pipelines: add authority={Permission.PipelineAuthority} to the definition to let them.";
            var conferrers = string.Join(", ", matching.Select(h => h.Authority ?? "an authority no longer trusted").Distinct());
            return $"{who} holds {name}, conferred by {conferrers}, but only {string.Join(", ", authorities)} may confer it.";
        }
        if (pipeline is null && authorities.Count == 0 && matching.All(h => h.Authority is null))
            return $"{who} holds {name}, but the authority that conferred it is no longer trusted.";

        if (!visiting.Add(name.Name))
            return $"{name.Name} requires itself.";
        foreach (var required in requires)
        {
            var definition = store?.Permissions.Find(required.Name) ?? MeepPermissions.Definition(required.Name);
            var why = WhyNotHeld(verified, required, null, definition?.Authorities ?? [], definition?.Requires ?? [], visiting, narrowing);
            if (why is not null)
                return $"{name} requires {required}: {why}";
        }
        visiting.Remove(name.Name);
        return null;
    }

    // Why a verification wasn't proven as a gate needs (@proof, Q299), or null if it was.
    private static string? WhyNotProven(VerifiedMessage verified, ProofSet proofs)
    {
        if (proofs.Allows(verified.Proof))
            return null;
        var who = verified.Subject is Credential credential ? $"{credential.KeyId}'s credential" : "The credential";
        return $"{who} was verified with {ProofSet.Describe(verified.Proof)}, and this needs {proofs}.";
    }

    // The permissions a verification holds and the names of the authorities that conferred them, as the store is now:
    // the credential's own, from its issuer, and its grants', from their signers. A grant revoked since is left out.
    private List<Conferred> Held(VerifiedMessage verified, Credential credential, bool recheck)
    {
        var issuer = store!.AuthorityOf(credential)?.Name;
        var held = credential.Permissions.Select(permission => new Conferred(permission, issuer)).ToList();
        foreach (var grant in verified.Grants)
        {
            if (recheck && store!.Revocations.WhyRevoked(grant) is not null)
                continue;
            if (grant.Terms.ValidBefore is { } before && (_now ??= DateTime.UtcNow) >= before)
                continue;
            held.Add(new Conferred(grant.Terms.Permission, store!.AuthorityOf(grant)?.Name));
        }
        return held;
    }

    // The permissions held that allow name, on target if there is one.
    private static List<Conferred> Matching(List<Conferred> held, PermissionName name, PermissionTarget? target) => target is null
        ? held.Where(h => h.Permission.Covers(name)).ToList()
        : held.Where(h => Targets.Allows(h.Permission, name.Name, target)).ToList();

    // What's held within a narrowing's list, each by the authority that conferred it, with the narrower scope where
    // both name one, as #holds narrows a pipeline's credential (PipelineCredentials.Within).
    private static List<Conferred> Narrowed(List<Conferred> held, IReadOnlyList<PermissionName> limit)
    {
        var kept = new List<Conferred>();
        foreach (var conferred in held)
        {
            if (limit.Any(l => l.Covers(conferred.Permission)))
            {
                kept.Add(conferred);
                continue;
            }
            foreach (var narrower in limit)
            {
                if (conferred.Permission.Covers(narrower))
                    kept.Add(conferred with { Permission = narrower });
            }
        }
        return kept;
    }

    private sealed record Conferred(PermissionName Permission, string? Authority);

    // A message reached under a narrowing, as a walk remembers joins.
    private readonly record struct JoinKey(Message Message, Narrowing? Narrowing)
    {
        public bool Equals(JoinKey other) => ReferenceEquals(Message, other.Message) && Equals(Narrowing, other.Narrowing);

        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Message), Narrowing);
    }
}

/// <summary>
/// The narrowings (<c>@trust</c>) a walk up a line has passed: the highest first, nearest the verifications above it,
/// then each below it. Two are equal if they list the same narrowings in the same order, so a walk that reaches a join
/// again by another way, past the same modules, reuses its answer.
/// </summary>
/// <param name="By">The module whose messages it narrows.</param>
/// <param name="Trusted">What they're trusted with of what was verified above them.</param>
/// <param name="Below">The narrowings below it, or null.</param>
internal sealed record Narrowing(ModuleInfo By, IReadOnlyList<PermissionName> Trusted, Narrowing? Below)
{
    /// <summary>The narrowings above <paramref name="message"/>: <paramref name="below"/>, and its own module's, if it has one.</summary>
    public static Narrowing? Past(Message message, Narrowing? below) =>
        message.EmittedBy is { Trust: { } trust } by ? new Narrowing(by, trust.Permissions, below) : below;

    /// <summary>Whether it's the narrowing a module that brings in text from outside has without <c>@trust</c> (Q368).</summary>
    public bool ByDefault => By.Trust is { ByDefault: true };

    /// <summary>Why the module narrows, for a refusal: its <c>@trust</c>, or that it brings in text from outside.</summary>
    public string Why => ByDefault ? $"{By} brings in text from outside" : $"{By} has @trust={Written(Trusted)}";

    /// <summary>A list of permissions as <c>@trust</c> takes it: <c>none</c>, a name, or names in quotes.</summary>
    public static string Written(IReadOnlyList<PermissionName> trusted) => trusted.Count switch
    {
        0 => "none",
        1 => trusted[0].Scope is null ? trusted[0].ToString() : $"\"{trusted[0]}\"",
        _ => $"\"{string.Join(' ', trusted)}\"",
    };

    /// <inheritdoc/>
    public bool Equals(Narrowing? other) =>
        other is not null && ReferenceEquals(By, other.By) && ReferenceEquals(Trusted, other.Trusted) && Equals(Below, other.Below);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(By), Below);
}

/// <summary>
/// What a message must hold: a permission as its definition, narrowed by the pipeline, says, and the thing a module is
/// about to touch, if it named one (<see cref="SDK.Modules.ModuleContext.Demand"/>), or why it can't be held at all.
/// </summary>
internal sealed class Requirement
{
    /// <summary>A permission to check as it stands, as <c>Verify.Permission</c> does; answers aren't kept on messages.</summary>
    public Requirement(Permission permission, PermissionTarget? target = null)
    {
        Permission = permission;
        Target = target;
        Name = permission.Name;
    }

    /// <summary>A requirement that can't be met, such as a permission that isn't defined, saying why.</summary>
    public Requirement(PermissionName name, string problem)
    {
        Permission = new Permission(name);
        Name = name;
        Problem = problem;
    }

    /// <summary>The permission as written at the gate, for saying what was needed.</summary>
    public PermissionName Name { get; init; }

    /// <summary>The permission, as defined and narrowed, that the message's credentials must hold.</summary>
    public Permission Permission { get; }

    /// <summary>What a scoped permission must match, such as a file's real path, or null.</summary>
    public PermissionTarget? Target { get; }

    /// <summary>Why no message can hold it, or null.</summary>
    public string? Problem { get; }

    /// <summary>The kinds of proof the credentials must have been verified with (<c>@proof</c>), or any.</summary>
    public ProofSet Proofs { get; init; }

    /// <summary>
    /// Whether answers for it are kept on messages: true for a gate's, which is made once for each trust store and
    /// asked for many messages; false for one made for a single check.
    /// </summary>
    public bool Kept { get; init; }

    /// <summary>
    /// Whether a module's <c>@trust</c> narrows the verifications above the messages it makes, for this requirement:
    /// true for a gate, and for a check on a target a message chose; false for a target the pipeline wrote in full, and
    /// for <c>meep.scripts.run</c> (lineage-holds.md, Q372).
    /// </summary>
    public bool Narrowed { get; init; } = true;

    /// <summary>This requirement, narrowed by <c>@trust</c> or not.</summary>
    public Requirement Narrowing(bool narrowed) => narrowed == Narrowed ? this : new Requirement(this) { Narrowed = narrowed };

    private Requirement(Requirement other)
    {
        Permission = other.Permission;
        Target = other.Target;
        Name = other.Name;
        Problem = other.Problem;
        Proofs = other.Proofs;
        Kept = other.Kept;
    }
}

/// <summary>A line's answer: why it doesn't carry a permission, or null if it does, and until when a yes holds.</summary>
/// <param name="WhyNot">Why not, or null.</param>
/// <param name="Until">A timestamp on <paramref name="Clock"/> after which a yes must be worked out again, or 0 for never.</param>
/// <param name="Clock">The clock <paramref name="Until"/> is on, the pipeline's (Q388); the system's when null.</param>
internal readonly record struct LineAnswer(string? WhyNot, long Until, TimeProvider? Clock = null)
{
    /// <summary>Whether it still holds.</summary>
    public bool Current => WhyNot is not null || Until == 0 || (Clock ?? TimeProvider.System).GetTimestamp() < Until;
}

/// <summary>
/// The answers kept on a message (<see cref="Message.GateAnswers"/>), by requirement. A few at most, replaced whole, so
/// gates on several threads can read and add at once; one lost in a race is only worked out again.
/// </summary>
internal static class GateAnswers
{
    private const int Most = 8;

    /// <summary>The answer kept on <paramref name="message"/> for <paramref name="requirement"/>, if it still holds.</summary>
    public static LineAnswer? Find(Message message, Requirement requirement)
    {
        switch (Volatile.Read(ref message.GateAnswers))
        {
            case Entry one when ReferenceEquals(one.Requirement, requirement):
                return one.Answer.Current ? one.Answer : null;
            case Entry[] many:
                foreach (var entry in many)
                {
                    if (ReferenceEquals(entry.Requirement, requirement))
                        return entry.Answer.Current ? entry.Answer : null;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>Keeps an answer on a message, in place of any it had for the same requirement.</summary>
    public static void Add(Message message, Requirement requirement, LineAnswer answer)
    {
        var entry = new Entry(requirement, answer);
        var before = Volatile.Read(ref message.GateAnswers);
        object after = before switch
        {
            null => entry,
            Entry one when ReferenceEquals(one.Requirement, requirement) => entry,
            Entry one => new[] { one, entry },
            Entry[] many => (Entry[])[.. many.Where(e => !ReferenceEquals(e.Requirement, requirement)).TakeLast(Most - 1), entry],
            _ => entry,
        };
        Interlocked.CompareExchange(ref message.GateAnswers, after, before);
    }

    private sealed record Entry(Requirement Requirement, LineAnswer Answer);
}

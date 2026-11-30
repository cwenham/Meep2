namespace Meep2.SDK.Security;

/// <summary>
/// What a part of a module may use of Meep's own permissions, whatever its message holds: a script's <c>holds=</c>
/// (scripts.md, gate 3). A check given one passes only if both the message holds the permission and this allows it,
/// so a script never does more than its message could, nor more than it says it needs. It narrows only Meep's own
/// permissions (<c>meep.…</c>); others are the message's alone.
/// </summary>
/// <param name="Holder">What it's for, as refusals name it: a script's name.</param>
/// <param name="Holds">Meep's permissions it may use, each perhaps scoped; none for none.</param>
public sealed record Attenuation(string Holder, IReadOnlyList<PermissionName> Holds)
{
    /// <summary>Why it doesn't allow <paramref name="permission"/> on <paramref name="target"/>, for a refusal.</summary>
    internal string WhyNot(string permission, string? target)
    {
        var on = target is null ? "" : $" on {target}";
        return Holds.Count == 0
            ? $"{Holder} holds none of Meep's permissions, so it can't use {permission}{on}. Give it holds=\"{permission}\" to let it."
            : $"{Holder} holds only {string.Join(", ", Holds)}, which doesn't allow {permission}{on}.";
    }
}

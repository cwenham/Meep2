using Meep2.SDK.Messages;

namespace Meep2.SDK.Security;

/// <summary>
/// Scopes that are a level of sensitivity rather than a pattern: <c>meep.sensitivity.reveal:compromising</c> is held for
/// everything up to compromising, so it covers <c>meep.sensitivity.reveal:delicate</c> (sensitivity.md, Q844, Q846).
/// </summary>
internal static class LevelScopes
{
    /// <summary>Whether the scopes of the permission called <paramref name="name"/> are levels.</summary>
    public static bool Uses(string name) => name is MeepPermissions.SensitivityReveal or MeepPermissions.SensitivityLower or MeepPermissions.SensitivitySend;

    /// <summary>Whether a permission held for <paramref name="held"/> is held for <paramref name="needed"/>, a level's name. A name that isn't a level's covers nothing.</summary>
    public static bool Covers(PermissionScope held, string needed) =>
        Level(held.Pattern) is { } most && Enum.TryParse<Sensitivity>(needed, ignoreCase: true, out var level) && level <= most;

    /// <summary>Why <paramref name="scope"/> can't be the scope of such a permission, or null if it can.</summary>
    public static string? WhyNot(string name, PermissionScope? scope) =>
        scope is null || (Level(scope.Pattern) is { } level && (name != MeepPermissions.SensitivitySend || level == Sensitivity.Classified))
            ? null
            : name == MeepPermissions.SensitivitySend && scope.Pattern != SensitivityLevels.NameOf(Sensitivity.Grave)
                ? $"{name} is only for classified messages, as in {name}:classified. Less sensitive ones need no permission, only @clear."
            : scope.Pattern == SensitivityLevels.NameOf(Sensitivity.Grave)
                ? $"{name} can't be held for grave messages: nothing {name switch { MeepPermissions.SensitivityLower => "lowers them", MeepPermissions.SensitivitySend => "lets them out", _ => "lets their text out" }}."
                : $"{name} is scoped by a level, delicate, compromising or classified, as in {name}:compromising, and {scope.Pattern} isn't one.";

    // The levels it can be held for: those that hide something, but not grave, which nothing lets out or lowers.
    private static Sensitivity? Level(string name) => name switch
    {
        "delicate" => Sensitivity.Delicate,
        "compromising" => Sensitivity.Compromising,
        "classified" => Sensitivity.Classified,
        _ => null,
    };
}

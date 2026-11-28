using Meep2.SDK.Security;

namespace Meep2.Daemon;

/// <summary>The <c>meep.daemon.*</c> permission each capability is.</summary>
public static class CapabilityNames
{
    private static readonly (Capabilities Capability, string Permission)[] s_all =
    [
        (Capabilities.Observe, MeepPermissions.DaemonObserve),
        (Capabilities.Inject, MeepPermissions.DaemonInject),
        (Capabilities.Control, MeepPermissions.DaemonControl),
    ];

    /// <summary>Each capability and its permission, in order.</summary>
    public static IReadOnlyList<(Capabilities Capability, string Permission)> All => s_all;

    /// <summary>The permissions <paramref name="capabilities"/> are, such as <c>meep.daemon.observe</c>.</summary>
    public static IReadOnlyList<string> Of(Capabilities capabilities) =>
        [.. s_all.Where(c => capabilities.HasFlag(c.Capability)).Select(c => c.Permission)];

    /// <summary>The permission one capability is.</summary>
    public static string PermissionOf(Capabilities capability) => s_all.First(c => c.Capability == capability).Permission;
}

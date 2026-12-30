using Meep2.Runtime;
using Meep2.SDK.Machines;
using Meep2.Secrets;
using Meep2.Security;

namespace Meep2.Daemon;

/// <summary>What the daemon has one of, and gives to every pipeline it hosts.</summary>
/// <param name="Trust">Its trust store, which their Verify modules check against.</param>
/// <param name="Marks">How sensitive databases and files are marked as.</param>
/// <param name="Secrets">Its vault.</param>
internal sealed record HostServices(TrustStoreSource Trust, MarksSource Marks, SecretStoreProvider Secrets)
{
    /// <summary>Where <c>Change</c> and <c>Check</c> keep machines.</summary>
    public required IMachineStore Machines { get; init; }

    /// <summary>Runs one of each standby pipeline among its Raft group; or null.</summary>
    public IStandbyGroup? Standby { get; init; }

    /// <summary>Merges the state of the pipelines that ask for it with the group's other daemons'; or null.</summary>
    public IMergeGroup? Merge { get; init; }
}

using Meep2.SDK.Modules;
using Meep2.Security;

namespace Meep2.Runtime.Verifying;

/// <summary>
/// Makes the <see cref="PeerTrust"/> a daemon's own meep:// links use, such as Raft's (raft.md, "Over meep://"): the
/// same one its pipelines' Sends and Listens are given.
/// </summary>
public static class PeerTrusts
{
    /// <summary>The trust a daemon proves who it is with, and checks other daemons against.</summary>
    /// <param name="trust">The daemon's trust store.</param>
    /// <param name="meepNames">The names the daemon answers to besides this machine's own (<c>meep-names</c>).</param>
    public static PeerTrust Of(TrustStoreSource trust, IReadOnlyList<string> meepNames)
    {
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(meepNames);
        return new PipelinePeerTrust(trust, meepNames);
    }
}

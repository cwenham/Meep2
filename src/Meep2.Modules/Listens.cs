using System.Net;
using System.Net.Sockets;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>What the Listens share about <c>meep.network.listen:public</c> and <c>:private</c> (Q313).</summary>
internal static class Listens
{
    /// <summary>
    /// <paramref name="address"/>, the address a Listen will bind to, if <paramref name="reach"/> allows it. Every network
    /// (<c>0.0.0.0</c>, <c>[::]</c>) is in neither reach, so only a permission held by name or unscoped allows it.
    /// </summary>
    /// <exception cref="PermissionDeniedException">The address isn't one the reach allows.</exception>
    public static IPAddress Within(IPAddress address, string host, NetworkReach reach)
    {
        if (reach == NetworkReach.Any || (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) && reach.Allows(address)))
            return address;
        throw new PermissionDeniedException(new PermissionName(MeepPermissions.NetworkListen),
            $"{host} is {address}, and the pipeline may listen only on {reach.Describe()} addresses (meep.network.listen:{reach.Describe()}).");
    }
}

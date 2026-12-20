using System.Net;

namespace Meep2.Daemon;

/// <summary>
/// Where a request to the daemon's API came from, for the log (Q786): its local socket, with the process at the other
/// end where the system says which, or an address on the network.
/// </summary>
/// <param name="Process">The client's process ID, over the local socket, if the system said.</param>
/// <param name="Address">The client's address, for a request from the network; null over the local socket.</param>
internal sealed record ClientOrigin(int? Process, IPAddress? Address)
{
    /// <summary>A request over the local socket, from <paramref name="process"/> if known.</summary>
    public static ClientOrigin Local(int? process) => new(process, null);

    /// <summary>A request from the network, from <paramref name="address"/>.</summary>
    public static ClientOrigin Remote(IPAddress? address) => new(null, address ?? IPAddress.None);

    /// <summary>
    /// Where it came from, as a phrase: "over the local socket, from process 1234 (meep)", or "from 192.168.1.20". The
    /// process's name is looked up now, so call it while the client is still connected.
    /// </summary>
    public override string ToString() => (Address, Process) switch
    {
        ({ } address, _) => $"from {address}",
        (null, { } process) => $"over the local socket, from process {process}{NameOf(process)}",
        _ => "over the local socket",
    };

    // " (name)" for a process, or nothing if it has gone or the system won't say.
    private static string NameOf(int process)
    {
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById(process);
            return $" ({running.ProcessName})";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return "";
        }
    }
}

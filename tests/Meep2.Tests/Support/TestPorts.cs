using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Meep2.Tests.Support;

/// <summary>
/// Hands out ports for tests to listen on: each of them once, and none that the system or another run of the tests would
/// give to anything else. So a test can note a port and listen on it later, or listen on it again after stopping.
/// </summary>
/// <remarks>
/// <para>
/// They come from below the range the system takes its own from, for connections and for listeners that ask for port 0:
/// 49152 and up on macOS and Windows, and 32768 and up on Linux. Each run of the tests claims a block at a time by
/// listening on its first port for as long as it runs, so two runs at once never share one.
/// </para>
/// <para>
/// A port isn't tried out before it's handed out. A process being started holds a copy of every socket open at that
/// moment until its own program loads, so a port bound and let go while another test starts ssh-keygen can't be bound
/// again for a few milliseconds, which is when the caller would want it.
/// </para>
/// </remarks>
public sealed class TestPorts : IDisposable
{
    private const int First = 10_000;
    private const int End = 32_500;
    private const int BlockSize = 500;
    private const int Blocks = (End - First) / BlockSize;

    private readonly Lock _lock = new();
    private readonly List<TcpListener> _claims = [];
    private readonly Queue<int> _ports = [];

    /// <summary>The ones this run of the tests uses.</summary>
    public static TestPorts OfThisRun { get; } = new();

    /// <summary>Returns a port that hasn't been handed out before, and that nothing listened on when its block was claimed.</summary>
    public int Next()
    {
        lock (_lock)
        {
            while (_ports.Count == 0)
                Claim();
            return _ports.Dequeue();
        }
    }

    /// <summary>Gives up its blocks, for another run to claim.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var claim in _claims)
                claim.Dispose();
            _claims.Clear();
            _ports.Clear();
        }
    }

    // Takes the first block nobody has, from a place that differs between runs, so that what an earlier run left behind
    // isn't talking to this one's ports.
    private void Claim()
    {
        for (var i = 0; i < Blocks; i++)
        {
            var first = First + (Environment.ProcessId + i) % Blocks * BlockSize;
            var claim = new TcpListener(IPAddress.Loopback, first);
            try
            {
                claim.Start();
            }
            catch (SocketException)
            {
                claim.Dispose(); // another run's, or some other program's
                continue;
            }
            _claims.Add(claim);
            // Listeners on any address count, as one on all of them doesn't stop another on 127.0.0.1 on macOS.
            var taken = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(listener => listener.Port).ToHashSet();
            foreach (var port in Enumerable.Range(first + 1, BlockSize - 1).Where(port => !taken.Contains(port)))
                _ports.Enqueue(port);
            return;
        }
        throw new InvalidOperationException($"Every block of ports for tests, from {First} to {End - 1}, is taken.");
    }
}

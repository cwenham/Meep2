using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The ports tests listen on, which nothing else may take before they do.</summary>
public class TestPortsTests
{
    [Test]
    public async Task No_port_is_handed_out_twice_even_to_runs_of_the_tests_at_once()
    {
        using var one = new TestPorts();
        using var other = new TestPorts();
        var ports = new ConcurrentBag<int>();
        // More than either claims at once.
        Parallel.For(0, 1_200, i => ports.Add((i % 2 == 0 ? one : other).Next()));

        await Assert.That(ports.Distinct().Count()).IsEqualTo(1_200);
    }

    [Test]
    public async Task The_system_gives_no_connection_or_listener_a_port_from_the_same_range()
    {
        using var ports = new TestPorts();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);

        var highest = Enumerable.Range(0, 600).Max(_ => ports.Next());
        await Assert.That(((IPEndPoint)listener.LocalEndpoint).Port).IsGreaterThan(highest);
        await Assert.That(((IPEndPoint)client.Client.LocalEndPoint!).Port).IsGreaterThan(highest);
    }

    [Test]
    public async Task A_port_listened_on_at_any_address_isnt_handed_out()
    {
        // Listened on before its block is given up, so whoever claims that next finds the port in use.
        using var before = new TestPorts();
        var held = before.Next();
        using var listener = new TcpListener(IPAddress.IPv6Any, held);
        listener.Start();
        before.Dispose();
        using var ports = new TestPorts();

        await Assert.That(Enumerable.Range(0, 600).Select(_ => ports.Next())).DoesNotContain(held);
    }
}

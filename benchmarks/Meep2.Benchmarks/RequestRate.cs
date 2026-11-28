using System.Diagnostics;
using Meep2.Daemon;
using Meep2.Plugins;

namespace Meep2.Benchmarks;

/// <summary>
/// How many API requests a second the daemon answers on its socket, each presenting a credential and signed, from
/// several clients at once (P3, phase 7), or with <c>--owner</c>, as the daemon's own user without one. Run with:
/// dotnet run -c Release -- requests [--clients 8] [--seconds 10] [--rounds 3] [--owner]
/// </summary>
internal static class RequestRate
{
    public static async Task<int> RunAsync(string[] args)
    {
        var clients = Option(args, "--clients", 8);
        var seconds = Option(args, "--seconds", 10);
        var rounds = Option(args, "--rounds", 3);

        var home = Directory.CreateTempSubdirectory("meep-requests-").FullName;
        var socketFolder = Directory.CreateTempSubdirectory("m").FullName;
        var options = new DaemonOptions
        {
            Plugins = new PluginOptions { Home = home },
            SocketPath = Path.Combine(socketFolder, "meep.sock"),
            Output = TextWriter.Null,
            Log = TextWriter.Null,
        };
        var owner = args.Contains("--owner");
        var keys = owner ? null : ClientKeys.Make(home);
        await using var daemon = new MeepDaemon(options);
        await daemon.StartAsync();
        Console.WriteLine($"{clients} clients, GET / {(owner ? "as the daemon's own user" : "with a signed credential")}, {seconds} s a round; {Environment.ProcessorCount} processors, .NET {Environment.Version}.");
        var connection = new Func<DaemonConnection>(() => new DaemonConnection { Address = options.Socket, Credential = keys?.Credential, Identity = keys?.Identity });

        await RoundAsync(connection, clients, TimeSpan.FromSeconds(10)); // warming up
        for (var round = 1; round <= rounds; round++)
        {
            var (requests, cpu, allocated) = await RoundAsync(connection, clients, TimeSpan.FromSeconds(seconds));
            Console.WriteLine($"Round {round}: {requests / seconds:N0} requests a second, {cpu / requests * 1000:N1} µs CPU and {allocated / requests:N0} B each");
        }
        return 0;
    }

    private static async Task<(long Requests, double CpuMs, long Allocated)> RoundAsync(Func<DaemonConnection> connection, int clients, TimeSpan length)
    {
        using var stop = new CancellationTokenSource(length);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var counts = await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => Task.Run(() => ClientAsync(connection(), stop.Token))));
        var requests = counts.Sum();
        return (requests, (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    private static async Task<long> ClientAsync(DaemonConnection connection, CancellationToken stop)
    {
        using var client = new DaemonClient(connection);
        long count = 0;
        while (!stop.IsCancellationRequested)
        {
            await client.InfoAsync(CancellationToken.None);
            count++;
        }
        return count;
    }

    private static int Option(string[] args, string name, int fallback)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? int.Parse(args[at + 1], System.Globalization.CultureInfo.InvariantCulture) : fallback;
    }
}

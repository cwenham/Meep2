using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime;
using Meep2.Codec;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Benchmarks;

/// <summary>
/// What meep:// costs (meep-transport.md): the wire alone, packing messages into compressed frames and reading them
/// back; and Send to Listen between two pipelines in this process over loopback, as two daemons would be, messages a
/// second end to end with each acknowledged. Run with: dotnet run -c Release -- meep [--messages 200000]. Needs
/// ssh-keygen, for the peer identity.
/// </summary>
/// <remarks>
/// The messages are Ticks with a short payload, each made from the one before by a step that names it, so each frame
/// carries a stub ancestor too. Both pipelines share one trust store and peer identity, which changes nothing measured.
/// </remarks>
internal static class MeepTransportCost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var messages = args.SkipWhile(a => a != "--messages").Skip(1).Select(int.Parse).FirstOrDefault(200_000);
        Console.WriteLine($"{Environment.ProcessorCount} processors, .NET {Environment.Version}, {(GCSettings.IsServerGC ? "server" : "workstation")} GC, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}.");
        Console.WriteLine();
        Wire(messages / 10, report: false); // warm up
        Wire(messages, report: true);
        Console.WriteLine();
        using var peer = await Peer.CreateAsync();
        Console.WriteLine($"Send to Listen over loopback, {messages:N0} messages, best of three:");
        foreach (var window in new[] { 256, 4096 })
        {
            await EndToEndAsync(peer, messages / 10, window); // warm up
            var best = TimeSpan.MaxValue;
            for (var run = 0; run < 3; run++)
                best = Min(best, await EndToEndAsync(peer, messages, window));
            Console.WriteLine($"  window={window,-5} {messages / best.TotalSeconds,12:N0} messages/s");
        }
        return 0;
    }

    // Packing frames of 64 messages and reading them back, as Send and Listen do, without the network.
    private static void Wire(int count, bool report)
    {
        var emitter = new ModuleInfo(1, "Interval", null);
        var step = new ModuleInfo(2, "Step", null);
        var made = new List<Message>(count);
        for (var i = 0; i < count; i++)
        {
            var tick = new Tick(i) { Payload = "frame from the camera", EmittedBy = emitter };
            made.Add(new Tick(i) { Payload = $"seen {i}", Parents = new Parents(tick), EmittedBy = step });
        }
        var options = new WriteOptions { FamNames = new HashSet<string>() };
        long packedBytes = 0;
        var frames = new List<byte[]>();
        var watch = Stopwatch.StartNew();
        using (var packer = new PeerPacker())
        {
            for (var at = 0; at < made.Count; at += 64)
            {
                var segment = PeerMessages.Write(made.Skip(at).Take(64), options);
                var bytes = packer.Pack(new MessagesFrame(0, at + 1, DateTime.UtcNow, segment));
                packedBytes += bytes.Length;
                frames.Add(bytes);
            }
        }
        var packing = watch.Elapsed;
        watch.Restart();
        var read = 0;
        using (var unpacker = new PeerUnpacker())
        {
            foreach (var bytes in frames)
            {
                foreach (var frame in unpacker.Unpack(bytes).OfType<MessagesFrame>())
                    read += PeerMessages.Read(frame.Segment, CodecLimits.Default, new BuildOptions()).Messages.Count;
            }
        }
        var reading = watch.Elapsed;
        if (read != count)
            throw new InvalidOperationException($"Read {read} of {count}.");
        if (!report)
            return;
        Console.WriteLine($"The wire alone, {count:N0} messages in frames of 64:");
        Console.WriteLine($"  packed   {count / packing.TotalSeconds,12:N0} messages/s");
        Console.WriteLine($"  read     {count / reading.TotalSeconds,12:N0} messages/s");
        Console.WriteLine($"  on the wire {(double)packedBytes / count,9:N1} bytes a message, compressed");
    }

    private static async Task<TimeSpan> EndToEndAsync(Peer peer, int count, int window)
    {
        var port = FreePort();
        var received = new Counter();
        var registry = new ModuleRegistry()
            .AddAssembly(CoreModules.Assembly)
            .AddAssembly(RuntimeModules.Assembly)
            .Add(typeof(Burst))
            .Add("Counted", () => new Counted(received));
        var options = new PipelineOptions { Trust = TrustStoreSource.Of(peer.Store), Credential = PipelineCredential.Owner("a benchmark built it") };
        await using var receiver = Load(registry, options, $"""
            Listen "meep://127.0.0.1:{port}/Bench" window={window}
                Counted
            """);
        var receiving = receiver.RunAsync();
        await ListeningAsync(port);
        await using var sender = Load(registry, options, $"""
            Burst {count}
                Send "meep://127.0.0.1:{port}/Bench" window={window}
            """);
        var watch = Stopwatch.StartNew();
        var sending = sender.RunAsync();
        while (Volatile.Read(ref received.Value) < count)
            await Task.Delay(1);
        var elapsed = watch.Elapsed;
        await sending.WaitAsync(TimeSpan.FromSeconds(30));
        receiver.Stop();
        await receiving.WaitAsync(TimeSpan.FromSeconds(30));
        return elapsed;
    }

    internal static Pipeline Load(ModuleRegistry registry, PipelineOptions options, string text)
    {
        var result = new PipelineLoader(registry).Load(MeeplangParser.Parse(new SourceFile("bench.meep", text)), options);
        return result.Pipeline ?? throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
    }

    private static async Task ListeningAsync(int port)
    {
        while (true)
        {
            using var probe = new TcpClient();
            try
            {
                await probe.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(10);
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>Counts what arrives.</summary>
    internal sealed class Counter
    {
        public long Value;
    }

    /// <summary>A source that emits its count of Ticks as fast as the modules under it take them.</summary>
    [Verb("Burst")]
    [Emits(typeof(Tick))]
    internal sealed class Burst(BurstParameters parameters) : ASource
    {
        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            for (var i = 1; i <= parameters.Count; i++)
            {
                await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                context.Emit(new Tick(i) { Payload = "frame from the camera" });
            }
        }
    }

    internal sealed record BurstParameters
    {
        [Positional]
        public required int Count { get; init; }
    }

    internal sealed class Counted(Counter counter) : AInflection<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.Value);
            return ValueTask.CompletedTask;
        }
    }

    // One trust store with an authority, and a peer identity it issued that may send and receive.
    private sealed class Peer : IDisposable
    {
        private readonly string _folder;

        private Peer(string folder, TrustStore store)
        {
            _folder = folder;
            Store = store;
        }

        public TrustStore Store { get; }

        public static async Task<Peer> CreateAsync()
        {
            var folder = Directory.CreateTempSubdirectory("meep-transport-").FullName;
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var trust = TrustFolder.In(folder);
            trust.Create();
            var ca = Path.Combine(folder, "ca");
            await SshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", ca);
            await SshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", trust.PeerKey);
            await SshKeygenAsync("-q", "-s", ca, "-I", "bench", "-z", "1", "-V", "-1h:+8h", "-O", "clear",
                "-O", $"extension:{MeepPermissions.PeerSend}@meep", "-O", $"extension:{MeepPermissions.PeerReceive}@meep", trust.PeerKey + ".pub");
            File.Move(trust.PeerKey + "-cert.pub", trust.PeerCredential);
            trust.AddAuthority("ca", Meep2.Security.PublicKey.Parse("ca", File.ReadAllText(ca + ".pub").Trim()), [TrustStore.CredentialNamespace]);
            return new Peer(folder, TrustStore.Load(trust));
        }

        private static async Task SshKeygenAsync(params string[] arguments)
        {
            var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"ssh-keygen {string.Join(' ', arguments)} failed: {await process.StandardError.ReadToEndAsync()}");
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }
}

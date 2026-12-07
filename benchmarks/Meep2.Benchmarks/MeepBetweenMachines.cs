using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Runtime;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Benchmarks;

/// <summary>
/// meep:// between two machines, with the trust stores <c>meep peer add</c> set up (in <c>MEEP_HOME</c>, or
/// <c>~/.meep</c>). On one machine: <c>meep-between listen [--port 7390] [--window 256]</c>, which prints what has
/// arrived each second until stopped. On the other: <c>meep-between send host [--port 7390] [--messages 200000]
/// [--window 256] [--runs 3]</c>, which sends one message first, to time the connection, then each run's messages,
/// timed from the first sent until the last is acknowledged. <c>listen --seen file</c> marks each Tick's number in a
/// file as it's handled, which a killed listener keeps; <c>meep-between seen count file…</c> says which of 1 to count
/// never arrived, and how many arrived more than once.
/// </summary>
internal static class MeepBetweenMachines
{
    public static async Task<int> RunAsync(string[] args)
    {
        var port = Option(args, "--port", 7390);
        var window = Option(args, "--window", 256);
        var home = Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } set
            ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".meep");
        var options = new PipelineOptions
        {
            Trust = TrustStoreSource.Of(TrustStore.Load(TrustFolder.In(home))),
            Credential = PipelineCredential.Owner("a benchmark built it"),
        };
        Console.WriteLine($"{Environment.MachineName}: {Environment.ProcessorCount} processors, .NET {Environment.Version}, {(GCSettings.IsServerGC ? "server" : "workstation")} GC, trust store in {home}.");
        return args switch
        {
            [_, "listen", ..] => await ListenAsync(options, port, window, args.SkipWhile(a => a != "--seen").Skip(1).FirstOrDefault()),
            [_, "seen", var count, .. var files] => Seen(long.Parse(count), files),
            [_, "send", var host, ..] => await SendAsync(options, host, port, window, Option(args, "--messages", 200_000), Option(args, "--runs", 3)),
            _ => Usage(),
        };
    }

    private static async Task<int> ListenAsync(PipelineOptions options, int port, int window, string? seen)
    {
        var received = new MeepTransportCost.Counter();
        using var marks = seen is null ? null : new SeenMarks(seen);
        var registry = marks is null
            ? Registry().Add("Counted", () => new MeepTransportCost.Counted(received))
            : Registry().Add("Counted", () => new Marked(received, marks));
        await using var receiver = MeepTransportCost.Load(registry, options, $"""
            Listen "meep://:{port}/Bench" window={window}
                Counted
            """);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        var receiving = receiver.RunAsync();
        Console.WriteLine($"Listening on port {port}, window={window}.");
        long last = 0;
        var watch = Stopwatch.StartNew();
        while (!stop.IsCancellationRequested && !receiving.IsCompleted)
        {
            try
            {
                await Task.Delay(1000, stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            var now = Volatile.Read(ref received.Value);
            if (now != last)
                Console.WriteLine($"  {watch.Elapsed.TotalSeconds,7:N0} s  {now,12:N0} in all  {now - last,10:N0} this second");
            last = now;
        }
        receiver.Stop();
        await receiving.WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine($"{last:N0} arrived.");
        return 0;
    }

    private static async Task<int> SendAsync(PipelineOptions options, string host, int port, int window, int messages, int runs)
    {
        var registry = Registry();
        Console.WriteLine($"To {host}:{port}, window={window}.");
        var first = await TimeAsync(registry, options, host, port, window, 1);
        Console.WriteLine($"  one message, connecting first: {first.TotalMilliseconds:N0} ms");
        for (var run = 0; run < runs; run++)
        {
            var elapsed = await TimeAsync(registry, options, host, port, window, messages);
            Console.WriteLine($"  {messages:N0} messages in {elapsed.TotalSeconds:N2} s: {messages / elapsed.TotalSeconds,10:N0} messages/s");
        }
        return 0;
    }

    // Until Send has had every message acknowledged: its finishing flush waits for that, up to drain=.
    private static async Task<TimeSpan> TimeAsync(ModuleRegistry registry, PipelineOptions options, string host, int port, int window, int count)
    {
        await using var sender = MeepTransportCost.Load(registry, options, $"""
            Burst {count}
                Send "meep://{host}:{port}/Bench" window={window} drain=10m
            """);
        var watch = Stopwatch.StartNew();
        await sender.RunAsync();
        return watch.Elapsed;
    }

    private static int Seen(long count, string[] files)
    {
        var marks = files.Select(f => new SeenMarks(f)).ToList();
        try
        {
            var missing = new List<long>();
            for (var n = 1L; n <= count; n++)
                if (!marks.Any(m => m.Has(n)))
                    missing.Add(n);
            var both = 0L;
            for (var n = 1L; n <= count; n++)
                if (marks.Count(m => m.Has(n)) > 1)
                    both++;
            foreach (var (file, mark) in files.Zip(marks))
                Console.WriteLine($"{file}: {mark.Handled:N0} handled, {mark.Repeats:N0} of them again");
            Console.WriteLine($"Of 1 to {count:N0}: {missing.Count:N0} never arrived, {both:N0} arrived at more than one listener.");
            if (missing.Count > 0)
                Console.WriteLine($"  missing from {missing[0]:N0} to {missing[^1]:N0}");
            return 0;
        }
        finally
        {
            marks.ForEach(m => m.Dispose());
        }
    }

    private static ModuleRegistry Registry() => new ModuleRegistry()
        .AddAssembly(CoreModules.Assembly)
        .AddAssembly(RuntimeModules.Assembly)
        .Add(typeof(MeepTransportCost.Burst));

    private static int Option(string[] args, string name, int otherwise) =>
        args.SkipWhile(a => a != name).Skip(1).Select(int.Parse).FirstOrDefault(otherwise);

    private static int Usage()
    {
        Console.Error.WriteLine("meep-between listen [--port 7390] [--window 256]");
        Console.Error.WriteLine("meep-between send host [--port 7390] [--messages 200000] [--window 256] [--runs 3]");
        return 2;
    }

    /// <summary>A bit for each Tick number in a memory-mapped file, so a listener killed with -9 keeps what it marked.</summary>
    private sealed class SeenMarks : IDisposable
    {
        private const long Header = 16; // what was handled, then how many of those again
        private const long Bits = 1L << 24;
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;

        public SeenMarks(string path)
        {
            _file = MemoryMappedFile.CreateFromFile(path, FileMode.OpenOrCreate, null, Header + Bits / 8);
            _view = _file.CreateViewAccessor();
        }

        public long Handled => _view.ReadInt64(0);

        public long Repeats => _view.ReadInt64(8);

        public bool Has(long n) => n is >= 0 and < Bits && (_view.ReadByte(Header + n / 8) & (1 << (int)(n % 8))) != 0;

        public void Mark(long n)
        {
            _view.Write(0, Handled + 1);
            if (n is < 0 or >= Bits)
                return;
            var at = Header + n / 8;
            var bits = _view.ReadByte(at);
            var bit = (byte)(1 << (int)(n % 8));
            if ((bits & bit) != 0)
                _view.Write(8, Repeats + 1);
            else
                _view.Write(at, (byte)(bits | bit));
        }

        public void Dispose()
        {
            _view.Dispose();
            _file.Dispose();
        }
    }

    /// <summary>Counts what arrives, and marks each Tick's number.</summary>
    private sealed class Marked(MeepTransportCost.Counter counter, SeenMarks marks) : AInflection<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            if (message is Tick tick)
                marks.Mark(tick.Count);
            Interlocked.Increment(ref counter.Value);
            return ValueTask.CompletedTask;
        }
    }
}

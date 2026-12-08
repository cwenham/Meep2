using System.Diagnostics;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using static Meep2.Benchmarks.ChainBenchmarks;

namespace Meep2.Benchmarks;

/// <summary>
/// What saving state costs a stateful pipeline: Enumerate stepping through a book, and Expect watching 1,000 keys,
/// with and without a store. Lines marked state-only are taken out to build it on main, which has no store, for the
/// same pipelines to compare, and the runs that save are left out there. Run with: dotnet run -c Release -- state-pipeline [--messages 200000] [--folder path]
/// </summary>
internal static class StatePipelineCost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var messages = args.SkipWhile(a => a != "--messages").Skip(1).Select(int.Parse).FirstOrDefault(200_000);
        var folder = args.SkipWhile(a => a != "--folder").Skip(1).FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), $"meep-state-bench-{Environment.ProcessId}");
        Console.WriteLine($"{Environment.ProcessorCount} processors, .NET {Environment.Version}, {messages:N0} messages, best of 5");
        foreach (var saved in new[] { false, true }) // on main: { false }
        {
            Report($"Enumerate stepping{(saved ? ", saved" : "")}", await BestAsync(() => EnumerateAsync(messages, saved, folder)));
            Report($"Expect by 1,000 keys every=1h{(saved ? ", saved" : "")}", await BestAsync(() => ExpectAsync(messages, saved, folder)));
        }
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        return 0;
    }

    private static void Report(string name, double rate) => Console.WriteLine($"{name,-45} {rate,12:N0} messages/s");

    private static async Task<double> BestAsync(Func<Task<double>> run)
    {
        var best = 0.0;
        for (var round = 0; round < 5; round++)
            best = Math.Max(best, await run());
        return best;
    }

    private static PipelineOptions Options(int messages, bool saved, string folder, string name)
    {
        var options = new PipelineOptions { BufferSize = messages };
        if (saved) // state-only
            options = options with { State = new StateSettings { Folder = Path.Combine(folder, name) } }; // state-only
        return options;
    }

    private static async Task<double> EnumerateAsync(int messages, bool saved, string folder)
    {
        var builder = new PipelineBuilder("Enumerate", Options(messages, saved, folder, "enumerate"));
        var sink = new Tally();
        builder.Chain(
            builder.AddSource(() => new Counter(messages)),
            builder.Add(() => new Enumerate(new EnumerateParameters { Book = new Book("Countries", Library.Countries) })),
            builder.Add(() => sink));
        await using var pipeline = builder.Build();
        var clock = Stopwatch.StartNew();
        await pipeline.RunAsync();
        sink.Check(messages);
        return messages / clock.Elapsed.TotalSeconds;
    }

    private static async Task<double> ExpectAsync(int messages, bool saved, string folder)
    {
        var builder = new PipelineBuilder("Expect", Options(messages, saved, folder, "expect"));
        builder.Chain(
            builder.AddSource(() => new Counter(messages)),
            builder.Add(() => new Expect(new ExpectParameters { By = Computed<object?>.From(m => ((Count)m).Value % 1000), Every = TimeSpan.FromHours(1) })));
        await using var pipeline = builder.Build();
        var clock = Stopwatch.StartNew();
        await pipeline.RunAsync();
        return messages / clock.Elapsed.TotalSeconds;
    }

    // Counts what arrives, of any type.
    private sealed class Tally : AInflection<Message>
    {
        private int _received;

        public void Check(int expected)
        {
            if (_received != expected)
                throw new InvalidOperationException($"Expected {expected} messages but {_received} arrived.");
        }

        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            _received++;
            return ValueTask.CompletedTask;
        }
    }
}

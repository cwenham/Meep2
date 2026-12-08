using System.Diagnostics;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Modules;
using static Meep2.Benchmarks.ChainBenchmarks;

namespace Meep2.Benchmarks;

/// <summary>
/// What Distribute costs to choose a copy, alone and in a pipeline, and which copies some keys take, so runs in two
/// processes or on two machines can be compared. Run with: dotnet run -c Release -- distribute [--messages 1000000]
/// </summary>
internal static class DistributeCost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var messages = args.SkipWhile(a => a != "--messages").Skip(1).Select(int.Parse).FirstOrDefault(1_000_000);
        string[] shortKeys = [.. Enumerable.Range(0, 1024).Select(i => $"customer-{i}")];
        string[] longKeys = [.. Enumerable.Range(0, 1024).Select(i => $"tenant-0042/region-eu-west/customer-{i:D8}/order-stream")];
        Count[] counts = [.. Enumerable.Range(0, 1024).Select(i => new Count(i))];

        var byNumber = Distributing(4, m => ((Count)m).Value);
        var byShort = Distributing(4, m => shortKeys[((Count)m).Value]);
        var byLong = Distributing(4, m => longKeys[((Count)m).Value]);
        var byId = new Distribute(new DistributeParameters { Copies = 4 });
        var by16 = Distributing(16, m => shortKeys[((Count)m).Value]);

        Time("LaneOf, a number key, 4 copies", i => byNumber.LaneOf(counts[i & 1023]));
        Time("LaneOf, a 13-character key, 4 copies", i => byShort.LaneOf(counts[i & 1023]));
        Time("LaneOf, a 60-character key, 4 copies", i => byLong.LaneOf(counts[i & 1023]));
        Time("LaneOf, a 13-character key, 16 copies", i => by16.LaneOf(counts[i & 1023]));
        Time("LaneOf, no key (the message's id), 4 copies", i => byId.LaneOf(counts[i & 1023]));

        var best = 0.0;
        for (var round = 0; round < 5; round++)
            best = Math.Max(best, await Pipeline(messages, shortKeys));
        Console.WriteLine($"{"Counter, Distribute 4 by a 13-character key, Increment",-55} {best,10:N0} messages/s");

        Console.WriteLine("Copies of customer-0 to customer-11 among 4: " + string.Join(",", Enumerable.Range(0, 12).Select(i => byShort.LaneOf(counts[i]) & 3)));
        return 0;
    }

    private static Distribute Distributing(int copies, Func<Meep2.SDK.Messages.Message, object?> key) =>
        new(new DistributeParameters { Copies = copies, By = Computed<object?>.From(key) });

    private static async Task<double> Pipeline(int messages, string[] keys)
    {
        var builder = new PipelineBuilder("Distribute", new PipelineOptions { BufferSize = messages });
        var sink = new Sink();
        var distribute = builder.Add(() => Distributing(4, m => keys[((Count)m).Value & 1023]));
        builder.Connect(builder.AddSource(() => new Counter(messages)), distribute);
        var end = builder.Add(() => sink);
        for (var lane = 0; lane < 4; lane++)
        {
            var step = builder.Add(() => new Increment());
            builder.Connect(distribute, step).Connect(step, end);
        }
        await using var pipeline = builder.Build();
        var clock = Stopwatch.StartNew();
        await pipeline.RunAsync();
        sink.Check(messages);
        return messages / clock.Elapsed.TotalSeconds;
    }

    private static void Time(string name, Func<int, int> work)
    {
        var sum = 0;
        for (var i = 0; i < 200_000; i++)
            sum += work(i);
        var best = double.MaxValue;
        long allocated = 0;
        for (var round = 0; round < 5; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 2_000_000; i++)
                sum += work(i);
            best = Math.Min(best, clock.Elapsed.TotalNanoseconds / 2_000_000);
            allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / 2_000_000;
        }
        Console.WriteLine($"{name,-55} {best,7:0.0} ns  {allocated,4} B  ({sum & 1})");
    }
}

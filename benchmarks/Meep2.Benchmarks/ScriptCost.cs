using Meep2.SDK.Modules;
using System.Diagnostics;
using System.Runtime;
using System.Text.Json;
using Meep2.Modules;
using Meep2.Scripting;
using Meep2.SDK.Messages;

namespace Meep2.Benchmarks;

/// <summary>
/// What a Lua script costs for each message (scripts, step 2), measured with a stopwatch so it runs quickly on a
/// small machine too. Run with: dotnet run -c Release -- scripts [--runs 200000].
/// </summary>
/// <remarks>
/// Each run makes a fresh environment, sets the time limit's hook, calls the script in a protected call and reads
/// what it returns. The scripts go from doing nothing, which is that overhead alone, to a loop of a million steps,
/// which shows what the time limit's hook costs against Lua's own speed.
/// </remarks>
internal static class ScriptCost
{
    private sealed record Reading(decimal Celsius, string Place) : Message;

    public static int Run(string[] args)
    {
        var runs = args.SkipWhile(a => a != "--runs").Skip(1).Select(int.Parse).FirstOrDefault(200_000);
        Console.WriteLine($"{Environment.ProcessorCount} processors, .NET {Environment.Version}, {(GCSettings.IsServerGC ? "server" : "workstation")} GC, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}.");
        var reading = new Reading(21.5m, "kitchen");
        var json = new JsonMessage(JsonDocument.Parse("""{"celsius": 21.5, "place": "kitchen", "tags": ["a", "b", "c"]}""").RootElement.Clone());

        Console.WriteLine("Per run, one thread, best of five:");
        Report("return nil", "return nil", null, runs);
        Report("a property, arithmetic", "return msg.Celsius * 9 / 5 + 32", reading, runs);
        Report("JSON members, arithmetic", "return msg.celsius * 9 / 5 + 32", json, runs);
        Report("a table of three fields", "return { place = msg.Place, f = msg.Celsius * 1.8 + 32, ok = true }", reading, runs);
        Report("a string built from parts", "return msg.Place:upper() .. ' at ' .. string.format('%.1f', msg.Celsius)", reading, runs);
        Report("pairs over a JSON message", "local n = 0 for k in pairs(msg) do n = n + 1 end return n", json, runs / 10);
        Report("a loop of 1,000,000 steps", "local n = 0 for i = 1, 1000000 do n = n + i end return n", null, Math.Max(1, runs / 20_000));
        Parallel(reading, runs);
        return 0;
    }

    private static void Report(string label, string text, Message? message, int runs)
    {
        using var script = LuaScript.Compile(new ScriptSource("bench", text), ScriptLimits.Default with { Timeout = TimeSpan.FromSeconds(10) });
        for (var i = 0; i < Math.Min(runs, 1000); i++)
            script.Run(message); // warm up
        var best = TimeSpan.MaxValue;
        long allocated = 0;
        for (var round = 0; round < 5; round++)
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < runs; i++)
                script.Run(message);
            watch.Stop();
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            if (watch.Elapsed < best)
            {
                best = watch.Elapsed;
                allocated = bytes;
            }
        }
        var each = best.TotalNanoseconds / runs;
        var time = each >= 1_000_000 ? $"{each / 1_000_000,8:N1} ms" : $"{each / 1000,8:N2} µs";
        Console.WriteLine($"  {label,-32} {time} {allocated / (double)runs,8:N0} B");
    }

    // Runs on every processor at once, each run taking a state from the script's pool.
    private static void Parallel(Message message, int runs)
    {
        using var script = LuaScript.Compile(new ScriptSource("bench", "return msg.Celsius * 9 / 5 + 32"), ScriptLimits.Default);
        System.Threading.Tasks.Parallel.For(0, 10_000, _ => script.Run(message));
        var watch = Stopwatch.StartNew();
        System.Threading.Tasks.Parallel.For(0, runs, _ => script.Run(message));
        watch.Stop();
        Console.WriteLine($"  {"on every processor at once",-32} {runs / watch.Elapsed.TotalSeconds,8:N0} runs a second");
    }
}

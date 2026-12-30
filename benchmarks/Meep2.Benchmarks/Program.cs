using BenchmarkDotNet.Running;

// What a subscription costs against the stats streams, measured over a running daemon rather than by BenchmarkDotNet:
// dotnet run -c Release -- subscriptions [--pipelines 50] [--modules 20] [--seconds 10] [--tick-ms 10] [--ticks-only]
if (args is ["subscriptions", ..])
    return await Meep2.Benchmarks.SubscriptionCost.RunAsync(args);

// What origins, traces and the counts by place cost a busy Fetch to Listen pair:
// dotnet run -c Release -- flows [--seconds 10] [--subscribe] [--places]
if (args is ["flows-micro", ..])
    return Meep2.Benchmarks.FlowMicro.Run();
if (args is ["flows", ..])
    return await Meep2.Benchmarks.FlowCost.RunAsync(args);

// What an @permission gate costs (permissions phase 4): dotnet run -c Release -- gates [--messages 200000]
if (args is ["gates", ..])
    return await Meep2.Benchmarks.GateCost.RunAsync(args);

// What a pipeline's own credential and Meep's own permissions cost (permissions phase 6):
// dotnet run -c Release -- meep-permissions [--messages 200000]
if (args is ["meep-permissions", ..])
    return await Meep2.Benchmarks.MeepPermissionCost.RunAsync(args);

// What a Lua script costs for each message (scripts, step 2): dotnet run -c Release -- scripts [--runs 200000]
if (args is ["scripts", ..])
    return Meep2.Benchmarks.ScriptCost.Run(args);

// The memory the fam chain keeps alive (M8, for Q7): dotnet run -c Release -- fam [--messages 100000]
if (args is ["fam", ..])
    return await Meep2.Benchmarks.FamCost.RunAsync(args);

// API requests a second with a signed credential, or as the owner (P3): dotnet run -c Release -- requests [--clients 8] [--seconds 10] [--owner]
if (args is ["requests", ..])
    return await Meep2.Benchmarks.RequestRate.RunAsync(args);

// What a flush costs while its module is busy (P2): dotnet run -c Release -- flush-wait [--modules 50] [--seconds 10]
if (args is ["flush-wait", ..])
    return await Meep2.Benchmarks.FlushWait.RunAsync(args);

// What recording costs (record-replay.md, phase 1): dotnet run -c Release -- recording [--messages 100000]
if (args is ["recording", ..])
    return Meep2.Benchmarks.RecordingCost.Run(args);

// What meep:// costs between daemons (meep-transport.md): dotnet run -c Release -- meep [--messages 200000]
if (args is ["meep", ..])
    return await Meep2.Benchmarks.MeepTransportCost.RunAsync(args);

// meep:// between two machines, with the trust stores meep peer add set up:
// dotnet run -c Release -- meep-between listen | send host [--messages 200000] [--window 256]
if (args is ["meep-between", ..])
    return await Meep2.Benchmarks.MeepBetweenMachines.RunAsync(args);

// What Distribute costs to choose a copy, and which copies some keys take: dotnet run -c Release -- distribute [--messages 1000000]
if (args is ["distribute", ..])
    return await Meep2.Benchmarks.DistributeCost.RunAsync(args);

// What hashing a tree's words costs Learn and Classify (sensitivity.md, Q935):
// dotnet run -c Release -- trees [--messages 2000] [--words 200] [--rounds 7]
if (args is ["trees", ..])
    return Meep2.Benchmarks.TreeCost.Run(args);

// What the state store costs (state-store.md): dotnet run -c Release -- state [--frames 200]
if (args is ["state", ..])
    return Meep2.Benchmarks.StateCost.Run(args);

// What saving state costs a stateful pipeline, against main: dotnet run -c Release -- state-pipeline [--messages 200000]
if (args is ["state-pipeline", ..])
    return await Meep2.Benchmarks.StatePipelineCost.RunAsync(args);

// Pick benchmarks from the command line, for example: dotnet run -c Release -- --filter '*Pipeline*'
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return 0;

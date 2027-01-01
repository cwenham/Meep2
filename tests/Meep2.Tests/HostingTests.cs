using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Meep2.Cli;
using Meep2.Daemon;
using Meep2.Daemon.Standby;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.Shared;
using Meep2.Tests.Support;
using OpenTelemetry.Trace;
using Numbers = Meep2.Tests.Support.Numbers;

namespace Meep2.Tests;

/// <summary>Step 7's answers: restarting and keeping pipelines, the daemon's settings, WebSockets, sampling, services and --detach.</summary>
public class HostingTests
{
    private const string Ticker = """
        Interval 20ms
            WriteLine "{msg}"
        """;

    // Stopped by its error policy once 20 messages have failed, then restarted as its policy says.
    private const string Flaky = """
        defaults
            on-error = stop-pipeline at 50%, restart-pipeline after 50ms up to 1 time
        Interval 1ms
            Fetch '/no/such/file.json'
        """;

    [Test]
    public async Task A_program_whose_wait_is_cancelled_is_killed()
    {
        Skip.When(OperatingSystem.IsWindows(), "This uses sh.");
        using var folder = new TemporaryFolder();
        var pidFile = Path.Combine(folder.Path, "pid");
        using var stop = new CancellationTokenSource();

        var running = DaemonService.RunAsync(new ServiceCommand(["sh", "-c", $"echo $$ > '{pidFile}'; exec sleep 30"]), stop.Token);
        await Wait.Until(() => File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0);
        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        await stop.CancelAsync();

        await Assert.That(async () => await running).Throws<OperationCanceledException>();
        await Wait.Until(() => !Alive(pid));

        static bool Alive(int pid)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    [Test]
    public async Task Defaults_set_how_long_a_finished_pipeline_stays_listed()
    {
        var hour = await TestRun.Start("""
            defaults
                keep-finished = 1h
            Interval 10ms count=1
                Sink
            """, run: false);
        var none = await TestRun.Start("""
            defaults
                keep-finished = none
            Interval 10ms count=1
                Sink
            """, run: false);
        var usual = await TestRun.Start("""
            Interval 10ms count=1
                Sink
            """, run: false);
        var wrong = await TestRun.Start("""
            defaults
                keep-finished = 3
            Interval 10ms count=1
                Sink
            """, run: false);

        await Assert.That(hour.Result.Pipeline!.Options.KeepFinished).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That(none.Result.Pipeline!.Options.KeepFinished).IsEqualTo(TimeSpan.Zero);
        await Assert.That(usual.Result.Pipeline!.Options.KeepFinished).IsEqualTo(TimeSpan.FromHours(24));
        await Assert.That(wrong.Diagnostics).Contains("This needs a duration, as in keep-finished = 24h, or none.");
    }

    [Test]
    public async Task The_error_policy_says_how_a_pipeline_is_restarted()
    {
        var counted = await TestRun.Start("""
            defaults
                on-error = restart-pipeline after 1m up to 5 times in 1h
            Interval 10ms count=1
                Sink
            """, run: false);
        var total = await TestRun.Start("""
            defaults
                on-error = restart-pipeline after 30s up to 2 times
            Interval 10ms count=1
                Sink
            """, run: false);
        var never = await TestRun.Start("""
            defaults
                on-error = restart-pipeline never
            Interval 10ms count=1
                Sink
            """, run: false);
        var onAModule = await TestRun.Start("""
            Interval 10ms count=1
                Sink @on-error="restart-pipeline after 1s up to 2 times"
            """, run: false);
        var misspelt = await TestRun.Start("""
            defaults
                on-error = restart-pipline after 1s up to 2 times
            Interval 10ms count=1
                Sink
            """, run: false);
        var unfinished = await TestRun.Start("""
            defaults
                on-error = restart-pipeline after 1s up to 2 times in
            Interval 10ms count=1
                Sink
            """, run: false);

        var restart = counted.Result.Pipeline!.Options.ErrorPolicy.RestartPipeline!;
        await Assert.That(restart.Delay).IsEqualTo(TimeSpan.FromMinutes(1));
        await Assert.That(restart.Times).IsEqualTo(5);
        await Assert.That(restart.Within).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That(total.Result.Pipeline!.Options.ErrorPolicy.RestartPipeline!.Within).IsNull();
        await Assert.That(never.Result.Pipeline!.Options.ErrorPolicy.RestartPipeline).IsNull();
        await Assert.That(ErrorPolicy.Default.RestartPipeline).IsNull();
        await Assert.That(onAModule.Diagnostics).Contains("restart-pipeline is for the whole pipeline");
        await Assert.That(misspelt.Diagnostics).Contains("Did you mean 'restart-pipeline'?");
        await Assert.That(unfinished.Diagnostics).Contains("restart-pipeline can end with a stretch of time");
    }

    [Test]
    public async Task A_restart_policy_counts_restarts_within_its_stretch_of_time()
    {
        var now = DateTimeOffset.UtcNow;
        var hourly = new PipelineRestart(TimeSpan.FromSeconds(1), 2, TimeSpan.FromHours(1));
        var ever = new PipelineRestart(TimeSpan.FromSeconds(1), 2);

        await Assert.That(hourly.Allows([now.AddHours(-3), now.AddHours(-2), now.AddMinutes(-5)], now)).IsTrue();
        await Assert.That(hourly.Allows([now.AddMinutes(-10), now.AddMinutes(-5)], now)).IsFalse();
        await Assert.That(ever.Allows([now.AddHours(-3)], now)).IsTrue();
        await Assert.That(ever.Allows([now.AddHours(-3), now.AddHours(-2)], now)).IsFalse();
    }

    [Test]
    public async Task Meep_run_restarts_a_pipeline_as_its_policy_says_then_gives_up()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("flaky.meep", Flaky.Replace("up to 1 time", "up to 2 times", StringComparison.Ordinal));
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["run", file], new SharedText(), TextWriter.Synchronized(error), folder.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(3);
        await Assert.That(error.ToString()).Contains("Restarting it in 50ms (restart 1 of at most 2).");
        await Assert.That(error.ToString()).Contains("Restarting it in 50ms (restart 2 of at most 2).");
        await Assert.That(error.ToString()).DoesNotContain("restart 3");
    }

    [Test]
    public async Task A_pipeline_that_finishes_stays_listed_with_its_final_counts()
    {
        await using var lab = await DaemonLab.StartAsync();
        await lab.Client.StartAsync(lab.Write("counted.meep", """
            Interval 10ms count=3
                WriteLine "{msg}"
            """));

        var finished = await lab.WaitFor("counted", PipelineStates.Finished);
        var detail = await lab.Client.GetAsync("counted");
        var restarted = await lab.Client.StartAsync(finished.Path); // one that has ended is replaced
        await lab.WaitFor("counted", PipelineStates.Finished);
        await lab.Client.StopAsync("counted"); // takes it off the list

        await Assert.That(finished.Reason).IsEqualTo("its sources finished");
        await Assert.That(finished.Ended).IsNotNull();
        await Assert.That(detail.Modules[0].Counts.Emitted).IsEqualTo(3);
        await Assert.That(detail.Ended).IsEqualTo(finished.Ended);
        await Assert.That(restarted.State).IsEqualTo(PipelineStates.Running);
        await Assert.That(await lab.Client.ListAsync()).IsEmpty();
        await Assert.That(lab.Log.ToString()).Contains("[counted] has finished, because its sources finished");
    }

    [Test]
    public async Task A_pipeline_whose_file_says_so_leaves_the_list_when_it_finishes()
    {
        await using var lab = await DaemonLab.StartAsync();
        await lab.Client.StartAsync(lab.Write("brief.meep", """
            defaults
                keep-finished = none
            Interval 10ms count=2
                WriteLine "{msg}"
            """));

        await Wait.Until(() => lab.Log.ToString().Contains("[brief] has finished", StringComparison.Ordinal));

        await Assert.That(await lab.Client.ListAsync()).IsEmpty();
    }

    [Test]
    public async Task The_daemon_restarts_a_failed_pipeline_as_its_policy_says()
    {
        await using var lab = await DaemonLab.StartAsync();
        await lab.Client.StartAsync(lab.Write("flaky.meep", Flaky));

        var failed = await lab.WaitFor("flaky", PipelineStates.Failed);

        await Assert.That(failed.Restarts).IsEqualTo(1);
        await Assert.That(failed.Reason).Contains("ended in errors");
        await Assert.That(lab.Log.ToString()).Contains("Restarting it in 50ms (restart 1 of at most 1).");
        await Assert.That(lab.Log.ToString()).Contains("[flaky] is running again");
        await Assert.That(lab.Log.ToString()).Contains("[flaky] has failed, because");
    }

    [Test]
    public async Task Stopping_a_pipeline_that_waits_to_restart_stops_it_for_good()
    {
        await using var lab = await DaemonLab.StartAsync();
        await lab.Client.StartAsync(lab.Write("flaky.meep", Flaky.Replace("after 50ms", "after 1h", StringComparison.Ordinal)));
        var waiting = await lab.WaitFor("flaky", PipelineStates.Restarting);

        await Wait.For(lab.Client.StopAsync("flaky"));

        await Assert.That(waiting.Reason).Contains("It starts again at");
        await Assert.That(await lab.Client.ListAsync()).IsEmpty();
    }

    [Test]
    public async Task The_daemon_starts_the_pipelines_it_was_given()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker), ("broken.meep", "Intervall 1s"));

        var running = await lab.Client.ListAsync();

        await Assert.That(running.Select(p => p.Name)).IsEquivalentTo(["ticker"]);
        await Assert.That(lab.Log.ToString()).Contains("[broken] broken didn't load.");
        await Assert.That(lab.Log.ToString()).Contains("There's no module called Intervall.");
    }

    [Test]
    public async Task The_settings_file_is_meeplang_and_lists_pipelines_and_telemetry()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("daemon.meep", """
            // What the daemon starts, and where it reports.
            defaults
                otlp = "http://localhost:4318"
                sample = 0.25
            const Elsewhere = "/elsewhere"
            Start "ticker.meep" watch=true
            Start "{Elsewhere}/feed.meep" dev=true
            Start "~/pipelines/home.meep"
            """);
        var typo = folder.Write("typo.meep", "Strat \"ticker.meep\"\n");
        var share = folder.Write("share.meep", "defaults\n    sample = 2\n");
        var flag = folder.Write("flag.meep", "Start \"ticker.meep\" watch=\"yes\"\n");

        var config = DaemonConfig.Load(path);

        await Assert.That(config.Start).IsEquivalentTo([
            new DaemonStart(Path.Combine(folder.Path, "ticker.meep"), Watch: true),
            new DaemonStart("/elsewhere/feed.meep", DeveloperMode: true),
            new DaemonStart(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "pipelines", "home.meep"))]);
        await Assert.That(config.Otlp).IsEqualTo("http://localhost:4318");
        await Assert.That(config.Sample).IsEqualTo(0.25);
        await Assert.That(DaemonConfig.Load(Path.Combine(folder.Path, "missing.meep")).Start).IsEmpty();
        await Assert.That(() => DaemonConfig.Load(typo)).Throws<FormatException>().WithMessageContaining("typo.meep(1,1): error: The daemon's settings have Start lines, not Strat");
        await Assert.That(() => DaemonConfig.Load(share)).Throws<FormatException>().WithMessageContaining("at most 1");
        await Assert.That(() => DaemonConfig.Load(flag)).Throws<FormatException>().WithMessageContaining("watch is true or false.");
    }

    [Test]
    public async Task A_websocket_carries_the_api_both_ways()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker));
        await using var socket = await lab.Client.OpenSocketAsync();
        var frames = new Frames(socket);

        await socket.SendAsync("list", "GET", "/pipelines");
        await socket.SendAsync("stats", "GET", "/pipelines/ticker/stats?every=50ms");
        await socket.SendAsync("tap", "GET", "/pipelines/ticker/modules/Interval/tap?where=" + Uri.EscapeDataString("msg.Count % 2 == 0"));
        await socket.SendAsync("inject", "POST", "/pipelines/ticker/modules/WriteLine/inject", text: "hello over a socket");
        await socket.SendAsync("42", "GET", "/nowhere");
        var list = await frames.Next(f => Id(f) == "list");
        var stats = await frames.Next(f => Id(f) == "stats");
        var tapped = await frames.Next(f => Id(f) == "tap");
        var injected = await frames.Next(f => Id(f) == "inject");
        var nowhere = await frames.Next(f => Id(f) == "42");
        await socket.CancelAsync("stats");
        var cancelled = await frames.Next(f => Id(f) == "stats" && f.GetProperty("event").GetString() == "end");
        await socket.SendRawAsync("not JSON");
        var refused = await frames.Next(f => f.GetProperty("id").ValueKind == JsonValueKind.Null);

        await Assert.That(list.GetProperty("status").GetInt32()).IsEqualTo(200);
        await Assert.That(list.GetProperty("body")[0].GetProperty("name").GetString()).IsEqualTo("ticker");
        await Assert.That(stats.GetProperty("event").GetString()).IsEqualTo("stats");
        await Assert.That(stats.GetProperty("data").GetProperty("modules").GetArrayLength()).IsEqualTo(2);
        await Assert.That(tapped.GetProperty("event").GetString()).IsEqualTo("message");
        await Assert.That(tapped.GetProperty("data").GetProperty("message").GetProperty("content").GetProperty("Count").GetInt32() % 2).IsEqualTo(0);
        await Assert.That(injected.GetProperty("status").GetInt32()).IsEqualTo(202);
        await Assert.That(nowhere.GetProperty("status").GetInt32()).IsEqualTo(404);
        await Assert.That(cancelled.GetProperty("data").GetProperty("reason").GetString()).IsEqualTo("cancelled");
        await Assert.That(refused.GetProperty("body").GetProperty("error").GetString()).StartsWith("That frame isn't JSON");
        await Wait.Until(() => lab.Output.ToString().Contains("hello over a socket", StringComparison.Ordinal));
    }

    [Test]
    public async Task Meep_start_without_a_daemon_says_how_to_get_one()
    {
        using var folder = new ShortTemporaryFolder();
        var file = folder.Write("ticker.meep", Ticker);
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["start", file], new SharedText(), error, folder.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(1);
        await Assert.That(error.ToString()).Contains("No meep daemon is running on");
        await Assert.That(error.ToString()).Contains("meep daemon install");
        await Assert.That(error.ToString()).Contains($"meep run {file}");
        await Assert.That(error.ToString()).Contains("--detach");
    }

    [Test]
    [Arguments("0.25", 0.25)]
    [Arguments("10%", 0.1)]
    [Arguments("1", 1.0)]
    public async Task Sample_takes_a_share_or_a_percentage(string written, double share)
    {
        var settings = HostSettings.Parse(["--sample", written, "ticker.meep"], new SharedText());

        await Assert.That(settings!.Sample).IsEqualTo(share);
        await Assert.That(settings.Files).IsEquivalentTo(["ticker.meep"]);
    }

    [Test]
    [NotInParallel("meep-host-public")]
    public async Task Meep_run_can_tell_clients_anywhere_its_id()
    {
        var settings = HostSettings.Parse(["--meep-host-public", "ticker.meep"], new SharedText());
        await Assert.That(settings!.MeepHostPublic).IsTrue();
        await Assert.That(settings.Options()).Contains("--meep-host-public"); // so --detach and the service keep it
        await Assert.That(HostSettings.Parse(["ticker.meep"], new SharedText())!.MeepHostPublic).IsFalse();

        using var folder = new TemporaryFolder();
        var file = folder.Write("counted.meep", """
            Interval 10ms count=1
                WriteLine "{msg.Count}"
            """);
        var before = MeepHosts.AnswerAnyone;
        try
        {
            MeepHosts.AnswerAnyone = false;
            var code = await Wait.For(MeepCommand.RunAsync(["run", "--meep-host-public", file], new SharedText(), new SharedText(), folder.Path, CancellationToken.None));

            await Assert.That(code).IsEqualTo(0);
            await Assert.That(MeepHosts.AnswerAnyone).IsTrue();
        }
        finally
        {
            MeepHosts.AnswerAnyone = before;
        }
    }

    [Test]
    public async Task Meep_run_can_name_hosts_known_to_be_meep()
    {
        var settings = HostSettings.Parse(["--meep-hosts", "meep-test-run.example, 100.64.0.9:8080", "--meep-hosts", "studio.local", "ticker.meep"], new SharedText());
        await Assert.That(settings!.MeepHosts).IsEquivalentTo(["meep-test-run.example", "100.64.0.9:8080", "studio.local"]);
        await Assert.That(string.Join(' ', settings.Options())).Contains("--meep-hosts meep-test-run.example,100.64.0.9:8080,studio.local"); // so --detach and the service keep them
        var error = new SharedText();
        await Assert.That(HostSettings.Parse(["--meep-hosts", "http://studio.local/", "ticker.meep"], error)).IsNull();
        await Assert.That(error.ToString()).Contains("--meep-hosts needs hosts known to be Meep");

        using var folder = new TemporaryFolder();
        var file = folder.Write("counted.meep", """
            Interval 10ms count=1
                WriteLine "{msg.Count}"
            """);
        await Assert.That(MeepHosts.MayTell("100.64.0.9:8080", "100.64.0.9")).IsFalse();
        var code = await Wait.For(MeepCommand.RunAsync(["run", "--meep-hosts", "100.64.0.9:8080", file], new SharedText(), new SharedText(), folder.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(MeepHosts.MayTell("100.64.0.9:8080", "100.64.0.9")).IsTrue();
    }

    [Test]
    public async Task Meep_run_refuses_a_share_it_cant_use()
    {
        var error = new SharedText();

        var code = await MeepCommand.RunAsync(["run", "--sample", "2", "ticker.meep"], new SharedText(), error, CancellationToken.None);

        await Assert.That(code).IsEqualTo(2);
        await Assert.That(error.ToString()).Contains("--sample needs the share of traces to record");
    }

    [Test]
    public async Task The_default_sampler_keeps_about_one_trace_in_ten_and_whole_traces()
    {
        var sampler = Telemetry.Sampler(Telemetry.DefaultSample);
        var all = Telemetry.Sampler(1);
        var kept = 0;
        for (var i = 0; i < 10_000; i++)
        {
            var root = new SamplingParameters(default, ActivityTraceId.CreateRandom(), "Interval", ActivityKind.Producer);
            if (sampler.ShouldSample(root).Decision == SamplingDecision.RecordAndSample)
                kept++;
        }
        var sampledParent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        var droppedParent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None);

        await Assert.That(kept).IsBetween(800, 1200);
        await Assert.That(sampler.ShouldSample(new SamplingParameters(sampledParent, sampledParent.TraceId, "Fetch", ActivityKind.Internal)).Decision).IsEqualTo(SamplingDecision.RecordAndSample);
        await Assert.That(sampler.ShouldSample(new SamplingParameters(droppedParent, droppedParent.TraceId, "Fetch", ActivityKind.Internal)).Decision).IsEqualTo(SamplingDecision.Drop);
        await Assert.That(all.ShouldSample(new SamplingParameters(default, ActivityTraceId.CreateRandom(), "Interval", ActivityKind.Producer)).Decision).IsEqualTo(SamplingDecision.RecordAndSample);
    }

    [Test]
    [NotInParallel("tracing")]
    public async Task A_trace_that_isnt_sampled_gets_no_spans_after_its_source()
    {
        var recorded = new ConcurrentQueue<Activity>();
        var unsampledChildren = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MeepTelemetry.Name,
            // Roots by their trace id, as a ratio sampler does; the rest follow their parent.
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                if (options.Parent == default)
                    return (options.TraceId.ToHexString()[^1] - '0') % 2 == 0 ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData;
                if ((options.Parent.TraceFlags & ActivityTraceFlags.Recorded) != 0)
                    return ActivitySamplingResult.AllDataAndRecorded;
                // A Listen in another test, continuing another host's unsampled trace, asks too, as it should.
                if (options.Parent.IsRemote)
                    return ActivitySamplingResult.PropagationData;
                Interlocked.Increment(ref unsampledChildren);
                return ActivitySamplingResult.PropagationData;
            },
            ActivityStopped = activity =>
            {
                if (activity.Recorded && (string?)activity.GetTagItem("meep.pipeline") == "sampled")
                    recorded.Enqueue(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var builder = new PipelineBuilder("sampled");
        var source = builder.AddSource(() => new Numbers([.. Enumerable.Range(1, 40)]), name: "Source");
        var doubler = builder.Add(() => new Map<Number>((number, context) => context.Emit(new Number(number.Value * 2))), name: "Doubler");
        builder.Chain(source, doubler, builder.Add(() => new Collect<Number>(), name: "Sink"));
        await using var pipeline = builder.Build();

        await Wait.For(pipeline.RunAsync());

        var roots = recorded.Where(s => s.Kind == ActivityKind.Producer).ToList();
        var hops = recorded.Where(s => s.Kind != ActivityKind.Producer).ToList();
        await Assert.That(roots.Count).IsBetween(1, 39); // some traces, not all
        await Assert.That(hops.Count).IsEqualTo(roots.Count * 2); // whole traces: the doubler and the sink
        foreach (var hop in hops)
            await Assert.That(roots.Select(r => r.TraceId)).Contains(hop.TraceId);
        await Assert.That(unsampledChildren).IsEqualTo(0); // nothing after an unsampled source asks for a span
    }

    [Test]
    public async Task Install_writes_a_launchd_agent_that_runs_the_daemon()
    {
        using var folder = new TemporaryFolder();
        var plan = DaemonService.Launchd(
            ["/usr/local/bin/meep", "daemon", "--otlp", "http://localhost:4318", "/Users/me/my <pipes>/ticker.meep"],
            "/Users/me/.meep",
            new Dictionary<string, string> { ["DOTNET_ROOT"] = "/Users/me/.dotnet" },
            Path.Combine(folder.Path, DaemonService.Label + ".plist"),
            "gui/501");

        await Assert.That(plan.Content).Contains("<string>/Users/me/my &lt;pipes&gt;/ticker.meep</string>");
        await Assert.That(plan.Content).Contains("<key>DOTNET_ROOT</key>\n        <string>/Users/me/.dotnet</string>");
        await Assert.That(plan.Content).Contains("<key>SuccessfulExit</key>");
        await Assert.That(plan.Content).Contains("<string>/Users/me/.meep/daemon/daemon.log</string>");
        await Assert.That(plan.Install.Select(c => c.ToString())).IsEquivalentTo([
            "launchctl bootout gui/501/io.github.cwenham.meep",
            "launchctl print gui/501/io.github.cwenham.meep",
            $"launchctl bootstrap gui/501 {plan.File}"]);
        await Assert.That(plan.Install[0].MayFail).IsTrue();

        // launchd won't load it again until the one that's running has stopped, which bootout doesn't wait for.
        await Assert.That(plan.Install[1].UntilItFails!.Value).IsGreaterThan(DaemonService.StopTimeout);
        await Assert.That(plan.Uninstall).IsEquivalentTo(plan.Install.Take(2));

        if (OperatingSystem.IsMacOS())
        {
            await File.WriteAllTextAsync(plan.File, plan.Content);
            var lint = Process.Start(new ProcessStartInfo("plutil", ["-lint", plan.File]) { RedirectStandardOutput = true })!;
            await lint.WaitForExitAsync();
            await Assert.That(lint.ExitCode).IsEqualTo(0);
        }
    }

    [Test]
    public async Task A_service_has_time_to_finish_what_its_pipelines_hold_before_it_is_killed()
    {
        // Left to itself, launchd kills it 5 seconds after asking it to stop, while its pipelines are still finishing.
        var none = new Dictionary<string, string>();
        string[] command = ["/usr/local/bin/meep", "daemon"];
        var seconds = DaemonService.StopTimeout.TotalSeconds;

        // Standby pipelines are handed over first, and state is saved after.
        await Assert.That(DaemonService.StopTimeout).IsGreaterThan(
            PipelineOptions.Default.DrainTimeout + StandbyHostOptions.DefaultHandOverWithin + StandbyHostOptions.ElectWithin);
        foreach (var runAs in new[] { null, "meep" })
        {
            await Assert.That(DaemonService.Launchd(command, "/Users/me/.meep", none, "/tmp/meep.plist", "system", runAs).Content)
                .Contains($"<key>ExitTimeOut</key>\n    <integer>{seconds:0}</integer>\n");
            await Assert.That(DaemonService.Systemd(command, none, "/tmp/meep.service", runAs).Content)
                .Contains($"\nTimeoutStopSec={seconds:0}\n\n[Install]");
        }
    }

    [Test]
    public async Task Installing_again_waits_for_the_daemon_that_is_stopping()
    {
        Skip.When(OperatingSystem.IsWindows(), "This uses sh.");
        using var folder = new TemporaryFolder();
        var asked = Path.Combine(folder.Path, "asked");

        // As launchctl print does: there for two asks, then gone.
        var gone = new ServiceCommand(["sh", "-c", $"echo >> '{asked}'; [ $(wc -l < '{asked}') -lt 3 ]"]) { UntilItFails = TimeSpan.FromMinutes(1) };
        await DaemonService.RunAsync(gone, CancellationToken.None);
        await Assert.That((await File.ReadAllLinesAsync(asked)).Length).IsEqualTo(3);

        var stuck = new ServiceCommand(["true"]) { UntilItFails = TimeSpan.Zero };
        await Assert.That(async () => await DaemonService.RunAsync(stuck, CancellationToken.None)).Throws<InvalidOperationException>()
            .WithMessageContaining("hadn't stopped");
    }

    [Test]
    public async Task Install_writes_a_systemd_user_service_that_runs_the_daemon()
    {
        var plan = DaemonService.Systemd(
            ["/usr/local/bin/meep", "daemon", "/home/me/my pipes/100%.meep"],
            new Dictionary<string, string> { ["MEEP_HOME"] = "/home/me/meep \"home\"" },
            "/home/me/.config/systemd/user/meep.service");

        await Assert.That(plan.Content).Contains("""ExecStart="/usr/local/bin/meep" "daemon" "/home/me/my pipes/100%%.meep" """.TrimEnd());
        await Assert.That(plan.Content).Contains("""Environment="MEEP_HOME=/home/me/meep \"home\"" """.TrimEnd());
        await Assert.That(plan.Content).Contains("Restart=on-failure");
        await Assert.That(plan.Content).Contains("WantedBy=default.target");
        await Assert.That(plan.Install.Select(c => c.ToString())).IsEquivalentTo([
            "systemctl --user daemon-reload",
            "systemctl --user enable meep.service",
            "systemctl --user restart meep.service"]);
    }

    [Test]
    public async Task A_system_service_is_installed_by_root()
    {
        Skip.When(OperatingSystem.IsWindows() || SystemAccounts.IsRoot, "This checks what happens without root, on macOS and Linux.");
        using var folder = new TemporaryFolder();

        var (install, _, installError) = await Meep(folder.Path, "daemon", "install", "--system", "--user", "meep");
        var (uninstall, _, uninstallError) = await Meep(folder.Path, "daemon", "uninstall", "--system");
        var (alone, _, aloneError) = await Meep(folder.Path, "daemon", "install", "--system");

        await Assert.That(install).IsEqualTo(1);
        await Assert.That(installError).Contains("A system service is installed by root: sudo meep daemon install --system --user meep");
        await Assert.That(uninstall).IsEqualTo(1);
        await Assert.That(uninstallError).Contains("sudo meep daemon uninstall --system");
        await Assert.That(alone).IsEqualTo(2);
        await Assert.That(aloneError).Contains("--system and --user go together");
    }

    [Test]
    public async Task Detach_runs_a_pipeline_in_the_background_until_it_is_killed()
    {
        Skip.When(OperatingSystem.IsWindows(), "--detach isn't supported on Windows yet.");
        using var folder = new TemporaryFolder();
        // Its command line names the folder, so it's stopped however the test ends, even if the test run is stopped.
        using var background = new DetachedProcesses(Path.GetFileName(folder.Path));
        var file = folder.Write("ticker.meep", """
            Interval 20ms
                WriteLine "tick {msg.Count}"
            """);

        var (code, output, _) = await Meep(folder.Path, "run", "--detach", file);
        var pid = int.Parse(output.Split("process ")[1].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
        var log = Path.Combine(folder.Path, "logs", "ticker.log");

        // It outlives the command that started it, and carries on writing to its log.
        await Wait.Until(() => File.Exists(log) && ReadShared(log).Contains("tick 3", StringComparison.Ordinal));
        await Assert.That(Running(pid)).IsTrue();
        Process.Start("kill", ["-TERM", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)])!.WaitForExit();
        await Wait.Until(() => !Running(pid));

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(output).StartsWith("Running ticker in the background, as process ");
        await Assert.That(output).Contains($"Its output and errors go to {log}");
        await Assert.That(ReadShared(log)).Contains("Stopping, as asked.");
        if (!OperatingSystem.IsWindows())
            await Assert.That(File.GetUnixFileMode(Path.GetDirectoryName(log)!)).IsEqualTo(PrivateFolders.Folder); // S7
    }

    [Test]
    public async Task Detach_reports_a_file_that_doesnt_load_as_the_foreground_would()
    {
        Skip.When(OperatingSystem.IsWindows(), "--detach isn't supported on Windows yet.");
        using var folder = new TemporaryFolder();
        var file = folder.Write("broken.meep", "Intervall 1s");

        var (code, output, error) = await Meep(folder.Path, "run", "--detach", file);

        await Assert.That(code).IsEqualTo(1);
        await Assert.That(output).IsEqualTo("");
        await Assert.That(error).Contains("There's no module called Intervall.");
    }

    // The meep program itself, as a separate process, since --detach starts meep again.
    private static async Task<(int Code, string Output, string Error)> Meep(string home, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep.exe" : "meep"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["MEEP_HOME"] = home;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Wait.For(process.WaitForExitAsync());
        return (process.ExitCode, await output, await error);
    }

    // Whether a process this one didn't start is still running.
    private static bool Running(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(stream).ReadToEnd();
    }

    private static string? Id(JsonElement frame) =>
        frame.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null ? id.ToString() : null;

    // Frames from a socket, read in the background, so a test can wait for the one it wants in any order.
    private sealed class Frames
    {
        private readonly ConcurrentQueue<JsonElement> _received = new();

        public Frames(DaemonSocket socket) => _ = Task.Run(async () =>
        {
            while (await socket.ReceiveAsync() is { } frame)
                _received.Enqueue(frame);
        });

        public async Task<JsonElement> Next(Func<JsonElement, bool> wanted)
        {
            JsonElement found = default;
            await Wait.Until(() =>
            {
                foreach (var frame in _received)
                {
                    if (wanted(frame))
                    {
                        found = frame;
                        return true;
                    }
                }
                return false;
            });
            return found;
        }
    }
}

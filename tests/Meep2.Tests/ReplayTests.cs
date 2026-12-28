using System.Collections.Concurrent;
using Meep2.Cli;
using Meep2.Codec;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

public class ReplayTests
{
    private static readonly DateTime Nine = new(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Replay_emits_what_was_recorded_with_its_ids_times_and_family()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");
        await TestRun.Start($$"""
            Numbers to=3 as Src
                Tally step=10
                    Record "{{path}}"
                    WriteLine "{fam.Src.Value}"
            """);
        using var reader = RecordingReader.Open(path);
        var recorded = reader.ReadSegments().SelectMany(s => s.Read().Messages).Select(r => r.Message).ToList();

        var run = await TestRun.Start($$"""
            Replay "{{path}}" speed=max as Again
                Sink
                WriteLine "{msg.Value}"
            """);

        // It can't say what it emits before it runs, so Meeplang warns that it can't check msg.Value.
        await Assert.That(run.Diagnostics).Contains("doesn't say what it emits");
        await Assert.That(run.Result.Pipeline).IsNotNull();
        var replayed = run.At("Sink").Cast<Number>().ToList();
        await Assert.That(replayed.Select(n => n.Value)).IsEquivalentTo([10, 20, 30]);
        await Assert.That(replayed.Select(n => n.Id)).IsEquivalentTo(recorded.Select(m => m.Id));
        await Assert.That(replayed.Select(n => n.Created)).IsEquivalentTo(recorded.Select(m => m.Created));
        await Assert.That(((Number)replayed[0].Fam["Src"]!).Value).IsEqualTo(1);
        await Assert.That(replayed[0].EmittedBy!.Name).IsEqualTo("Again");
        await Assert.That(run.Output.ToString()).IsEqualTo("10\n20\n30\n".Replace("\n", Environment.NewLine, StringComparison.Ordinal));
    }

    [Test]
    public async Task A_replay_sends_each_key_to_the_copy_the_recording_did()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");
        var recording = await TestRun.Start($$"""
            Numbers to=40 as Src
                Record "{{path}}"
                Distribute 4 by msg.Value
                    Tally
                        Sink
            """);
        var replay = await TestRun.Start($$"""
            Replay "{{path}}" speed=max as Src
                Distribute 4 by msg.Value
                    Tally
                        Sink
            """);

        var recorded = CopyOfEachKey(recording);
        var replayed = CopyOfEachKey(replay);
        await Assert.That(recorded.Count).IsEqualTo(40);
        await Assert.That(replayed).IsEquivalentTo(recorded);
        // And where any other process would send them, as StableHashTests pins.
        await Assert.That(Enumerable.Range(1, 12).Select(key => replayed[key])).IsEquivalentTo([2, 2, 2, 3, 2, 0, 2, 3, 3, 0, 3, 0]);
    }

    // Which copy each key from Src took: copies are numbered in order, so the n-th Tally by number is copy n.
    private static Dictionary<int, int> CopyOfEachKey(TestRun run)
    {
        var tallies = run.At("Sink").Cast<Number>().ToList();
        var copies = tallies.Select(t => t.EmittedBy!.Number).Distinct().Order().ToList();
        return tallies.ToDictionary(t => ((Number)t.Fam["Src"]!).Value, t => copies.IndexOf(t.EmittedBy!.Number));
    }

    [Test]
    public async Task A_replay_at_full_speed_loses_nothing_to_a_slow_module_further_down()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder, "rec.meeprec", [.. Enumerable.Range(1, 200).Select(i => (i, Nine.AddSeconds(i)))]);

        var run = await TestRun.Start($"""
            Replay "{path}" speed=max
                Tally step=1
                    Dawdle @buffer=2
                        Sink
            """);

        await Assert.That(run.Result.Pipeline).IsNotNull();
        await Assert.That(run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo(Enumerable.Range(1, 200));
    }

    [Test]
    public async Task Replay_keeps_the_recorded_pace_times_the_speed()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder, "rec.meeprec", (1, Nine), (2, Nine.AddMinutes(1)), (3, Nine.AddMinutes(3)));
        var time = new FakeTime();

        await using var running = TestRun.Begin($"""
            Replay "{path}" speed=2
                Sink
            """, time: time);
        await Wait.Until(() => running.Run.At("Sink").Count == 1 && time.TimerCount == 1);
        time.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(30);
        await Assert.That(running.Run.At("Sink").Count).IsEqualTo(1);
        time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => running.Run.At("Sink").Count == 2 && time.TimerCount == 1);
        time.Advance(TimeSpan.FromMinutes(1));

        await Wait.Until(() => running.Run.At("Sink").Count == 3);
    }

    [Test]
    public async Task Replay_waits_out_a_gap_longer_than_a_timer_can()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder, "rec.meeprec", (1, Nine), (2, Nine.AddDays(60)));
        var time = new FakeTime();

        await using var running = TestRun.Begin($"""
            Replay "{path}"
                Sink
            """, time: time);
        await Wait.Until(() => running.Run.At("Sink").Count == 1 && time.TimerCount == 1);
        time.Advance(TimeSpan.FromDays(59));
        await Task.Delay(30);
        await Assert.That(running.Run.At("Sink").Count).IsEqualTo(1);
        time.Advance(TimeSpan.FromDays(1));

        await Wait.Until(() => running.Run.At("Sink").Count == 2);
        await Assert.That(running.Run.At("Sink").OfType<Number>().Select(n => n.Value)).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task From_and_to_replay_only_what_was_made_between()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder, "rec.meeprec", (1, Nine), (2, Nine.AddMinutes(1)), (3, Nine.AddMinutes(2)), (4, Nine.AddMinutes(3)));

        var run = await TestRun.Start($"""
            Replay "{path}" speed=max from="2026-12-04 09:01" to="2026-12-04T09:02:00Z"
                Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([2, 3]);
    }

    [Test]
    public async Task A_star_replays_each_recording_in_the_order_they_started()
    {
        using var folder = new TemporaryFolder();
        Write(folder, "a.meeprec", (3, Nine.AddDays(1)));
        Write(folder, "b.meeprec", (1, Nine), (2, Nine.AddMinutes(1)));
        folder.Write("c.txt", "not one");

        var run = await TestRun.Start($"""
            Replay "{folder.Path}/*.meeprec" speed=max
                Sink
            """);

        await Assert.That(run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    public async Task A_recording_cut_short_replays_up_to_the_cut_then_says_where()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");
        long firstSegmentEnds;
        using (var writer = RecordingWriter.Open(path, new RecordingHeader { Pipeline = "elsewhere", Started = Nine }))
        {
            writer.Add(Made(1, Nine));
            writer.Flush();
            firstSegmentEnds = writer.Length;
            writer.Add(Made(2, Nine.AddMinutes(1)));
        }
        using (var file = File.OpenWrite(path))
            file.SetLength(firstSegmentEnds + 12);

        var run = await TestRun.Start($"""
            Replay "{path}" speed=max
                Sink
                Sink as Errors @errors
            """);

        await Assert.That(run.At("Sink").OfType<Number>().Select(n => n.Value)).IsEquivalentTo([1]);
        var error = (ErrorMessage)run.At("Errors").Single();
        await Assert.That(error.Error).Contains("Couldn't replay all of");
        await Assert.That(error.Error).Contains("cut short");
    }

    [Test]
    public async Task What_it_replays_is_untrusted_so_cant_choose_a_file()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder, "rec.meeprec", (1, Nine));

        var run = await TestRun.Start($$"""
            Replay "{{path}}" speed=max
                Save "{{folder.Path}}/out-{msg.Value}.txt"
                    Sink as Errors @errors
            """);

        await Assert.That(File.Exists(Path.Combine(folder.Path, "out-1.txt"))).IsFalse();
        await Assert.That(run.At("Errors").Count + run.Unhandled.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task What_it_replays_can_trigger_a_file_named_in_full_but_cant_choose_one_or_pass_a_gate()
    {
        using var folder = new TemporaryFolder();
        var path = await RecordANumber(folder);

        var run = await TestRun.Start($$"""
            Replay "{{path}}" speed=max
                Save "{{folder.Path}}/named.txt"
                Record "{{folder.Path}}/again.meeprec"
                Save "{{folder.Path}}/chosen-{msg.Value}.txt"
                    Sink as Refused @errors
                Sink as Gated @permission=meep.files.write
            """);

        await Assert.That(File.Exists(Path.Combine(folder.Path, "named.txt"))).IsTrue().Because("the pipeline named the file in full");
        using (var again = RecordingReader.Open(Path.Combine(folder.Path, "again.meeprec")))
            await Assert.That(again.ReadSegments().SelectMany(s => s.Read().Messages).Count()).IsEqualTo(1);
        await Assert.That(File.Exists(Path.Combine(folder.Path, "chosen-10.txt"))).IsFalse();
        await Assert.That(run.At("Refused").OfType<PermissionDenied>().Single().Reasons.Single())
            .Contains("Replay #1 brings in text from outside, so what's made from its messages can't choose ");
        await Assert.That(run.At("Gated")).IsEmpty().Because("a gate asks who vouches for the message");
    }

    [Test]
    public async Task What_it_replays_triggers_only_what_the_pipeline_holds()
    {
        using var folder = new TemporaryFolder();
        var path = await RecordANumber(folder);

        var run = await TestRun.Start($$"""
            #holds meep.files.read
            Replay "{{path}}" speed=max
                Save "{{folder.Path}}/named.txt"
                    Sink as Refused @errors
            """);

        await Assert.That(File.Exists(Path.Combine(folder.Path, "named.txt"))).IsFalse();
        await Assert.That(run.At("Refused").OfType<PermissionDenied>().Single().Reasons.Single()).Contains("doesn't hold meep.files.write for ");
    }

    [Test]
    public async Task Trust_on_a_Replay_lets_its_messages_choose_what_it_lists()
    {
        using var folder = new TemporaryFolder();
        var path = await RecordANumber(folder);

        var run = await TestRun.Start($$"""
            Replay "{{path}}" speed=max @trust="meep.files.write:{{folder.Path}}/inbox/**"
                Save "{{folder.Path}}/inbox/{msg.Value}.txt"
                Save "{{folder.Path}}/outside-{msg.Value}.txt"
                    Sink as Refused @errors
            """);

        await Assert.That(File.Exists(Path.Combine(folder.Path, "inbox", "10.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "outside-10.txt"))).IsFalse();
        await Assert.That(run.At("Refused").OfType<PermissionDenied>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task What_the_recorded_pipeline_narrowed_stays_narrowed_whatever_the_Replay_trusts()
    {
        using var folder = new TemporaryFolder();
        var path = await RecordANumber(folder, trust: "@trust=none");

        var run = await TestRun.Start($$"""
            Replay "{{path}}" speed=max @trust=all
                Save "{{folder.Path}}/{msg.Value}.txt"
                    Sink as Refused @errors
            """);

        await Assert.That(File.Exists(Path.Combine(folder.Path, "10.txt"))).IsFalse();
        await Assert.That(run.At("Refused").OfType<PermissionDenied>().Single().Reasons.Single()).Contains("Src has @trust=none");
    }

    // A recording of one number, 10, made by a real run, so it has the family a pipeline's messages have, up to that
    // pipeline's own credential.
    private static async Task<string> RecordANumber(TemporaryFolder folder, string trust = "")
    {
        var path = Path.Combine(folder.Path, "rec.meeprec");
        await TestRun.Start($"""
            Numbers to=1 as Src {trust}
                Tally step=10
                    Record "{path}"
            """);
        return path;
    }

    [Test]
    [Arguments("speed=0", "speed= needs max, or a number more than zero")]
    [Arguments("speed=fast", "speed= needs max, or a number more than zero")]
    [Arguments("from=12", "Expected")]
    public async Task Its_parameters_are_checked_as_it_loads(string parameter, string expected)
    {
        var run = await TestRun.Start($"""
            Replay "/nowhere.meeprec" {parameter}
                Sink
            """, run: false);

        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task There_has_to_be_a_recording_to_replay()
    {
        using var folder = new TemporaryFolder();

        var run = await TestRun.Start($"""
            Replay "{folder.Path}/none-*.meeprec"
                Sink as Errors @errors
            """);

        var error = (ErrorMessage)run.At("Errors").Single();
        await Assert.That(error.Error).Contains("There are no recordings matching");
    }

    [Test]
    public async Task Speeds_read_as_numbers_or_max()
    {
        await Assert.That(ReplaySpeed.Parse("10", null).Factor).IsEqualTo(10d);
        await Assert.That(ReplaySpeed.Parse("0.5", null).Factor).IsEqualTo(0.5d);
        await Assert.That(ReplaySpeed.Parse("MAX", null).IsMax).IsTrue();
        await Assert.That(ReplaySpeed.TryParse("-1", null, out _)).IsFalse();
        await Assert.That(ReplaySpeed.TryParse("Infinity", null, out _)).IsFalse();
    }

    [Test]
    public async Task On_a_clock_of_its_own_a_pipeline_stamps_times_and_deadlines_by_it()
    {
        var time = new FakeTime();

        await using var running = TestRun.Begin("""
            Interval 1h @expires=1m
                Sink
            """, time: time);
        await Wait.Until(() => running.Run.At("Sink").Count == 1);

        var tick = running.Run.At("Sink").Single();
        await Assert.That(tick.Created).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Assert.That(tick.Expires!.Value.Remaining).IsEqualTo(TimeSpan.FromMinutes(1));
        await Assert.That(tick.Expires!.Value.ToUniversalTime()).IsEqualTo(FakeTime.Start.UtcDateTime.AddMinutes(1));
        time.Advance(TimeSpan.FromSeconds(45));
        await Assert.That(tick.Expires!.Value.Remaining).IsEqualTo(TimeSpan.FromSeconds(15));
        await Assert.That(tick.Expires!.Value.HasPassed).IsFalse();
        time.Advance(TimeSpan.FromSeconds(15));
        await Assert.That(tick.Expires!.Value.HasPassed).IsTrue();
    }

    [Test]
    public async Task A_deadline_set_on_another_clock_keeps_its_time_left()
    {
        var clock = new FakeTime();
        var message = new Number(1) { Expires = Deadline.After(TimeSpan.FromMinutes(5)) };

        var on = message.ExpiresOn(clock);

        await Assert.That(on - clock.GetTimestamp()).IsGreaterThan(TimeSpan.FromMinutes(4).Ticks);
        await Assert.That(on - clock.GetTimestamp()).IsLessThanOrEqualTo(TimeSpan.FromMinutes(5).Ticks);
    }

    [Test]
    public async Task Meep_run_replay_runs_a_pipeline_on_a_recording_and_its_clock()
    {
        using var folder = new TemporaryFolder();
        var recording = TickRecording(folder, """
            Interval 1m as Ticks
                Record "ticks.meeprec"
            """);
        // The pending version renamed the recorded module, and has a source that wasn't recorded.
        var pending = folder.Write("ticks.meep", """
            Interval 1m as Beats
                WriteLine "tick {msg.Count} at {msg.Created:HH:mm:ss}"
            Interval 45s
                WriteLine "other {msg.Count} at {msg.Created:HH:mm:ss}"
            """);
        var output = new SharedText();
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["run", "--replay", recording, pending], output, error, folder.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToList();
        await Assert.That(string.Join(", ", lines)).IsEqualTo(
            "other 1 at 09:00:00, other 2 at 09:00:45, other 3 at 09:01:30, tick 1 at 09:00:00, tick 2 at 09:01:00, tick 3 at 09:02:00");
        await Assert.That(error.ToString()).Contains("Replayed 3 messages");
    }

    [Test]
    public async Task Meep_run_replay_can_trigger_a_file_named_in_full_but_not_choose_one()
    {
        using var folder = new TemporaryFolder();
        var recording = Path.Combine(folder.Path, "ticks.meeprec");
        // Recorded by a real run, so the ticks descend from that run's own credential, as recordings' messages do.
        await TestRun.Start($"""
            Interval 10ms count=2 as Ticks
                Record "{recording}"
            """);
        var pending = folder.Write("ticks.meep", $$"""
            Interval 10ms count=2 as Ticks
                Save "{{folder.Path}}/named.txt"
                Save "{{folder.Path}}/chosen-{msg.Count}.txt"
                    WriteLine "refused: {msg.Error}" @errors
            """);
        var output = new SharedText();
        var error = new SharedText();

        using var home = new TemporaryFolder();
        var code = await Wait.For(MeepCommand.RunAsync(["run", "--replay", recording, pending], output, error, home.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0).Because(error.ToString());
        await Assert.That(File.Exists(Path.Combine(folder.Path, "named.txt"))).IsTrue().Because($"{output}\n{error}");
        await Assert.That((await File.ReadAllLinesAsync(Path.Combine(folder.Path, "named.txt"))).Length).IsEqualTo(2);
        await Assert.That(Directory.GetFiles(folder.Path, "chosen-*")).IsEmpty();
        await Assert.That(output.ToString()).Contains("Ticks brings in text from outside, so what's made from its messages can't choose ");
    }

    [Test]
    public async Task A_replay_waits_for_every_source_to_start_before_it_moves_the_clock()
    {
        using var folder = new TemporaryFolder();
        const string text = """
            Interval 1m as Ticks
                Sink
            SlowToStart
                Sink
            """;
        var session = ReplaySession.Open(TickRecording(folder, text));
        var received = new ConcurrentQueue<(string Module, Message Message)>();
        var registry = new ModuleRegistry()
            .AddAssembly(CoreModules.Assembly)
            .Add("Sink", () => new TestSink(received))
            .Add("SlowToStart", () => new SlowToStart());
        var options = new PipelineOptions
        {
            Credential = Meep2.SDK.Security.PipelineCredential.Owner("a test built it"),
            Time = session.Clock,
            StandIns = session.StandIns(_ => new Dictionary<int, int> { [1] = 1 }, RecordingTrust.None),
        };
        var loaded = new PipelineLoader(registry).Load(Script.Parse(text), options);
        await using var pipeline = loaded.Pipeline ?? throw new InvalidOperationException(string.Join("\n", loaded.Diagnostics));

        var running = pipeline.RunAsync();
        await Wait.For(session.RunAsync(pipeline.WhenQuietAsync, CancellationToken.None));
        pipeline.Stop();
        await Wait.For(running);

        await Assert.That(received.Count(r => r.Message is Tick)).IsEqualTo(3);
        await Assert.That(received.Select(r => r.Message).OfType<Number>().Select(n => n.Created)).IsEquivalentTo([Nine.AddSeconds(30)]);
    }

    // Takes a while to set its timer, as any source may on a busy machine, then emits once half a minute has passed.
    private sealed class SlowToStart : ASource
    {
        protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Thread.Sleep(200);
            await Task.Delay(TimeSpan.FromSeconds(30), context.Time, cancellationToken);
            context.Emit(new Number(1));
        }
    }

    [Test]
    public async Task Meep_run_replay_says_which_recorded_modules_match_nothing()
    {
        using var folder = new TemporaryFolder();
        var recording = TickRecording(folder, """
            Interval 1m as Ticks
                Record "ticks.meeprec"
            """);
        var pending = folder.Write("other.meep", """
            Read "elsewhere.txt"
                WriteLine "{msg.Text}"
            """);
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["run", "--replay", recording, pending], new SharedText(), error, folder.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(1);
        await Assert.That(error.ToString()).Contains("Ticks, recorded in");
        await Assert.That(error.ToString()).Contains("matches no module of other.meep");
    }

    [Test]
    public async Task A_dry_run_says_what_outlets_would_have_done_and_fetches_anyway()
    {
        using var folder = new TemporaryFolder();
        using var home = new TemporaryFolder();
        folder.Write("in.txt", "hello");
        folder.Write("data.txt", "from a file");
        var pipeline = folder.Write("dry.meep", $$"""
            Read "{{folder.Path}}/in.txt"
                Save "{{folder.Path}}/out-{msg.Text}.txt"
                Fetch "data.txt" root="{{folder.Path}}"
                    WriteLine "fetched {msg.Text}"
                Send "http://127.0.0.1:9/never"
            """);
        var output = new SharedText();
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["run", "--dry", pipeline], output, error, home.Path, CancellationToken.None));
        var all = new SharedText();
        var allCode = await Wait.For(MeepCommand.RunAsync(["run", "--dry=all", pipeline], all, error, home.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(allCode).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(folder.Path, "out-hello.txt"))).IsFalse();
        var dry = output.ToString();
        await Assert.That(dry).Contains($"Save #2 would have: {folder.Path}/out-hello.txt");
        await Assert.That(dry).Contains("WriteLine #4 would have: fetched from a file");
        await Assert.That(dry).Contains("Send #5 would have: http://127.0.0.1:9/never");
        var stubbedAll = all.ToString();
        await Assert.That(stubbedAll).Contains($"Fetch #3 would have: {folder.Path}/data.txt");
        await Assert.That(stubbedAll).DoesNotContain("fetched");
    }

    [Test]
    public async Task A_dry_run_says_where_outlets_would_really_go_and_what_would_be_refused()
    {
        using var folder = new TemporaryFolder();
        using var home = new TemporaryFolder();
        folder.Write("in.txt", "alice");
        var pipeline = folder.Write("dry.meep", $$"""
            #holds "meep.files.read:{{folder.Path}}/**" "meep.files.write:{{folder.Path}}/inbox/**"
            Read "{{folder.Path}}/in.txt"
                Save "{msg.Text}.txt" root="{{folder.Path}}/inbox"
                Save "{{folder.Path}}/elsewhere/{msg.Text}.txt"
                Save "../{msg.Text}.txt" root="{{folder.Path}}/inbox"
                Send "http://127.0.0.1:9/never"
                Record "~/{msg.Text}.meeprec"
            """);
        var output = new SharedText();
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["run", "--dry", pipeline], output, error, home.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await Assert.That(lines).Contains($"Save #2 would have: {folder.Path}/inbox/alice.txt");
        await Assert.That(lines.Single(l => l.StartsWith("Save #3", StringComparison.Ordinal)))
            .StartsWith($"Save #3 would have been refused, for {folder.Path}/elsewhere/alice.txt: ").And.Contains("doesn't hold meep.files.write for");
        await Assert.That(lines.Single(l => l.StartsWith("Save #4", StringComparison.Ordinal)))
            .StartsWith("Save #4 would have been refused: ").And.Contains("is outside");
        await Assert.That(lines.Single(l => l.StartsWith("Send #5", StringComparison.Ordinal)))
            .StartsWith("Send #5 would have been refused, for http://127.0.0.1:9/never: ").And.Contains("meep.network.send");
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await Assert.That(lines.Single(l => l.StartsWith("Record #6", StringComparison.Ordinal)))
            .StartsWith($"Record #6 would have been refused, for {userHome}/alice.meeprec: ");
        await Assert.That(Directory.Exists(Path.Combine(folder.Path, "inbox"))).IsFalse();
    }

    [Test]
    public async Task A_dry_runs_stub_stands_behind_the_gate_its_module_would()
    {
        var stub = Meep2.SDK.Modules.DryRunStubs.For(typeof(NeedsNotes), _ => null);

        await Assert.That(stub.ModuleType).IsEqualTo(typeof(NeedsNotes));
        await Assert.That(Meep2.SDK.Security.RequiresPermissionAttribute.Of(stub.ModuleType).Select(p => p.ToString())).IsEquivalentTo(["ReadNotes"]);
    }

    [Test]
    public async Task A_dry_replay_runs_the_pending_version_on_yesterday_and_changes_nothing()
    {
        using var folder = new TemporaryFolder();
        var recording = TickRecording(folder, """
            Interval 1m as Ticks
                Record "ticks.meeprec"
            """);
        var pending = folder.Write("ticks.meep", $$"""
            Interval 1m as Ticks
                Save "{{folder.Path}}/tick-{msg.Count}.txt"
                Record "{{folder.Path}}/again.meeprec"
            """);
        var output = new SharedText();

        using var home = new TemporaryFolder();
        var code = await Wait.For(MeepCommand.RunAsync(["run", "--replay", recording, "--dry", pending], output, new SharedText(), home.Path, CancellationToken.None));

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(string.Join(", ", Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal))).IsEqualTo("ticks.meep, ticks.meeprec");
        // An unsigned recording's ticks are untrusted input, so a path they choose would be refused (Q436, Q445).
        await Assert.That(output.ToString()).Contains($"Save #2 would have been refused, for {folder.Path}/tick-3.txt: ");
        await Assert.That(output.ToString()).Contains("Ticks brings in text from outside");
        await Assert.That(output.ToString()).Contains($"Record #3 would have: {folder.Path}/again.meeprec");
    }

    // Three ticks from Interval 1m as Ticks, a minute apart from nine, recorded with this pipeline text.
    private static string TickRecording(TemporaryFolder folder, string text)
    {
        var path = Path.Combine(folder.Path, "ticks.meeprec");
        var emitter = new Meep2.SDK.Modules.ModuleInfo(1, "Interval", "Ticks");
        using var writer = RecordingWriter.Open(path, new RecordingHeader { Pipeline = "ticks", PipelineText = text, Started = Nine });
        for (var i = 0; i < 3; i++)
        {
            var tick = new Tick(i + 1);
            tick.Restore(Guid.CreateVersion7(Nine.AddMinutes(i)), Nine.AddMinutes(i));
            tick.EmittedBy = emitter;
            writer.Add(tick);
        }
        return path;
    }

    // A recording, made elsewhere, of numbers made at these times.
    private static string Write(TemporaryFolder folder, string name, params (int Value, DateTime Created)[] numbers)
    {
        var path = Path.Combine(folder.Path, name);
        using var writer = RecordingWriter.Open(path, new RecordingHeader { Pipeline = "elsewhere", Started = numbers[0].Created });
        foreach (var (value, created) in numbers)
            writer.Add(Made(value, created));
        return path;
    }

    private static Number Made(int value, DateTime created)
    {
        var number = new Number(value);
        number.Restore(Guid.CreateVersion7(created), created);
        return number;
    }
}

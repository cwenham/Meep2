using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;
using Meep2.SDK.Library;

namespace Meep2.Tests;

/// <summary>Modules carrying their state over a restart (state-store.md), under a fake clock.</summary>
public class StatePipelineTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // Flushes only when the pipeline stops, so the fake clock's moves don't write frames in between.
    private static StateSettings In(TemporaryFolder temp, Func<bool>? synchronised = null) => new()
    {
        Folder = Path.Combine(temp.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = synchronised ?? (() => true),
    };

    private static IReadOnlyList<long> Ticks(TestRun run) => [.. run.At("Sink").OfType<Tick>().Select(t => t.Count)];

    private static async Task<IReadOnlyList<long>> TicksAfterRestart(string text, int before, TimeSpan away, Func<FakeTime, TestRun, Task>? then = null)
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        await using (var first = TestRun.Begin(text, time: time, state: In(temp)))
        {
            await Wait.Until(() => Ticks(first.Run).Count >= 1);
            for (var i = 1; i < before; i++)
            {
                await Wait.Until(() => time.TimerCount >= 2); // the store's and the Interval's
                time.Advance(Minute);
                var count = i + 1;
                await Wait.Until(() => Ticks(first.Run).Count >= count);
            }
        }
        time.Advance(away);
        await using var second = TestRun.Begin(text, time: time, state: In(temp));
        await Task.Delay(100);
        if (then is not null)
            await then(time, second.Run);
        await Task.Delay(50);
        return Ticks(second.Run);
    }

    // The next tick due on the old schedule, half a minute after the restart.
    private static async Task NextTick(FakeTime time, TestRun run)
    {
        var had = Ticks(run).Count;
        await Wait.Until(() => time.TimerCount >= 2);
        time.Advance(Minute / 2);
        await Wait.Until(() => Ticks(run).Count > had);
    }

    [Test]
    public async Task Interval_ticks_once_for_what_it_missed_then_keeps_its_schedule()
    {
        var ticks = await TicksAfterRestart("Interval 1m\n    Sink", before: 3, away: 10.5 * Minute, NextTick);
        await Assert.That(ticks).IsEquivalentTo(new long[] { 13, 14 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Interval_with_missed_skip_carries_on_with_the_next_tick_due()
    {
        var ticks = await TicksAfterRestart("Interval 1m missed=skip\n    Sink", before: 3, away: 10.5 * Minute, NextTick);
        await Assert.That(ticks).IsEquivalentTo(new long[] { 14 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Interval_with_missed_all_ticks_for_each_it_missed_up_to_its_count()
    {
        var ticks = await TicksAfterRestart("Interval 1m missed=all count=8\n    Sink", before: 3, away: 10.5 * Minute);
        await Assert.That(ticks).IsEquivalentTo(new long[] { 4, 5, 6, 7, 8 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Interval_that_reached_its_count_stays_finished()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var first = await TestRun.Start("Interval 1m count=1\n    Sink", state: In(temp), time: time);
        await Assert.That(Ticks(first)).Count().IsEqualTo(1);
        var second = await TestRun.Start("Interval 1m count=1\n    Sink", state: In(temp), time: time);
        await Assert.That(Ticks(second)).IsEmpty();
    }

    [Test]
    public async Task Enumerate_carries_on_from_its_place()
    {
        using var temp = new TemporaryFolder();
        const string text = "Numbers to=3\n    Enumerate \"Countries\"\n        Sink";
        var first = await TestRun.Start(text, state: In(temp));
        var second = await TestRun.Start(text, state: In(temp));
        await Assert.That(first.At("Sink").OfType<BookItem>().Select(b => b.Index)).IsEquivalentTo(new long[] { 0, 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(second.At("Sink").OfType<BookItem>().Select(b => b.Index)).IsEquivalentTo(new long[] { 3, 4, 5 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task State_damaged_stop_refuses_to_start_on_damaged_state_and_carry_on_starts_with_what_was_read()
    {
        using var temp = new TemporaryFolder();
        const string body = "Numbers to=2\n    Enumerate \"Countries\"\n        Sink";
        _ = await TestRun.Start(body, state: In(temp));
        _ = await TestRun.Start(body, state: In(temp)); // a second generation, to fall back to
        var newest = Directory.GetFiles(Path.Combine(temp.Path, "p"), "*.snapshot").Max()!;
        var bytes = await File.ReadAllBytesAsync(newest);
        bytes[^3] ^= 0xFF;
        await File.WriteAllBytesAsync(newest, bytes);

        var stop = await TestRun.Start("defaults\n    state-damaged = stop\n" + body, run: false, state: In(temp));
        await Assert.That(stop.Diagnostics.ToString()).IsEqualTo("");
        await Assert.That(stop.Result.Pipeline!.Options.State!.Damaged).IsEqualTo(StateDamaged.Stop);
        await using (stop.Result.Pipeline)
            await Assert.ThrowsAsync<StateDamagedException>(() => stop.Result.Pipeline.RunAsync());
        await Assert.That(File.Exists(newest)).IsTrue();

        var carryOn = await TestRun.Start("defaults\n    state-damaged = carry-on\n" + body, state: In(temp));
        await Assert.That(carryOn.At("Sink").OfType<BookItem>().Select(b => b.Index)).IsEquivalentTo(new long[] { 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var wrong = await TestRun.Start("defaults\n    state-damaged = maybe\n" + body, run: false, state: In(temp));
        await Assert.That(wrong.Diagnostics).Contains("state-damaged needs carry-on or stop");
    }

    // What a crash would leave: the folder as it is now, before a clean stop writes its last snapshot.
    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from).Where(f => Path.GetFileName(f) is not ("lock" or "owner")))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
    }

    private static void PutBack(string copy, string folder)
    {
        foreach (var file in Directory.GetFiles(folder).Where(f => Path.GetFileName(f) is not ("lock" or "owner")))
            File.Delete(file);
        CopyFolder(copy, folder);
    }

    [Test]
    public async Task Batch_sends_after_a_crash_what_it_held_without_a_lease()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var settings = In(temp);
        var crashed = Path.Combine(temp.Path, "crashed");
        const string text = """
            Interval 1d
                Where false
                    Batch 10 within=1h
                        Sink
            """;
        await using (var first = TestRun.Begin(text, time: time, state: settings))
        {
            await Wait.Until(() => time.TimerCount >= 2);
            var batch = first.Pipeline.Modules.Single(m => m.Verb == "Batch");
            first.Pipeline.Inject(batch, new Tick(1) { Payload = "a" });
            first.Pipeline.Inject(batch, new Tick(2) { Payload = "b" });
            await Wait.Until(() => first.Pipeline.GetStats(batch).Handled >= 2);
            await first.Pipeline.FlushStateAsync();
            CopyFolder(settings.Folder!, crashed);
        }
        PutBack(crashed, settings.Folder!);

        await using var second = TestRun.Begin(text, time: time, state: settings);
        await Wait.Until(() => time.TimerCount >= 3); // the store's, the Interval's, and Batch's within
        await Assert.That(second.Run.At("Sink")).IsEmpty();
        time.Advance(TimeSpan.FromHours(1));
        await Wait.Until(() => second.Run.At("Sink").OfType<Batched>().Any());
        var sent = second.Run.At("Sink").OfType<Batched>().Single();
        await Assert.That(sent.Parents.Select(p => (string)((Tick)p).Payload!)).IsEquivalentTo(new[] { "a", "b" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task State_show_json_gives_each_value_as_JSON_with_messages_whole()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var settings = In(temp);
        const string text = """
            Interval 1d
                Where false
                    Batch 10
                        Sink
            """;
        await using (var run = TestRun.Begin(text, time: time, state: settings))
        {
            await Wait.Until(() => time.TimerCount >= 2);
            var batch = run.Pipeline.Modules.Single(m => m.Verb == "Batch");
            run.Pipeline.Inject(batch, new Tick(7) { Payload = "a" });
            await Wait.Until(() => run.Pipeline.GetStats(batch).Handled >= 1);
            await run.Pipeline.FlushStateAsync();

            var detail = Meep2.Daemon.StateReports.Read(settings.Folder!, "p", running: true, entries: true);
            var held = detail.Containers.Single(c => c.Name == "held").Entries!.Single().Value;
            var interval = detail.Containers.Single(c => c.Verb == "Interval" && c.Name == "tick").Entries!.Single().Value;

            await Assert.That(held.GetProperty("type").GetString()).IsEqualTo("Tick");
            await Assert.That(held.GetProperty("content").GetProperty("Count").GetInt64()).IsEqualTo(7);
            await Assert.That(held.GetProperty("content").GetProperty("Payload").GetString()).IsEqualTo("a");
            await Assert.That(interval[0].GetInt64()).IsEqualTo(1); // an IStateEntry's fields, in the order it writes them
            await Assert.That(DateTime.Parse(interval[1].GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind)).IsEqualTo(FakeTime.Start.UtcDateTime);
        }
    }

    [Test]
    public async Task A_stop_keeps_a_part_filled_batch_for_the_restart_when_state_is_saved_and_sends_it_when_not()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        const string text = """
            Interval 1d
                Where false
                    Batch 10 within=1h
                        Sink
            """;
        static async Task<TestRun> HoldTwo(string text, FakeTime time, StateSettings? state)
        {
            await using var run = TestRun.Begin(text, time: time, state: state);
            await Wait.Until(() => time.TimerCount >= (state is null ? 1 : 2));
            var batch = run.Pipeline.Modules.Single(m => m.Verb == "Batch");
            run.Pipeline.Inject(batch, new Tick(1) { Payload = "a" });
            run.Pipeline.Inject(batch, new Tick(2) { Payload = "b" });
            await Wait.Until(() => run.Pipeline.GetStats(batch).Handled >= 2);
            return run.Run;
        }

        var unsaved = await HoldTwo(text, new FakeTime(), state: null);
        await Assert.That(unsaved.At("Sink").OfType<Batched>().Single().Parents.Count).IsEqualTo(2);

        var saved = await HoldTwo(text, time, In(temp));
        await Assert.That(saved.At("Sink")).IsEmpty();

        await using var second = TestRun.Begin(text, time: time, state: In(temp));
        await Wait.Until(() => time.TimerCount >= 3); // the store's, the Interval's, and Batch's within
        time.Advance(TimeSpan.FromHours(1));
        await Wait.Until(() => second.Run.At("Sink").OfType<Batched>().Any());
        await Assert.That(second.Run.At("Sink").OfType<Batched>().Single().Parents.Select(p => (string)((Tick)p).Payload!)).IsEquivalentTo(new[] { "a", "b" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_stop_keeps_what_Zip_waits_with_for_the_restart_rather_than_making_errors()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        const string text = """
            + Interval 1d payload="left"
            + Interval 1d payload="right"
            Zip by msg.Payload
                Sink
            """;
        await using (var first = TestRun.Begin(text, time: time, state: In(temp)))
        {
            await Wait.Until(() => time.TimerCount >= 3);
            var intervals = first.Pipeline.Modules.Where(m => m.Verb == "Interval").ToList();
            var zip = first.Pipeline.Modules.Single(m => m.Verb == "Zip");
            first.Pipeline.Inject(intervals[0], new Tick(101) { Payload = "order-7" });
            await Wait.Until(() => first.Pipeline.GetStats(zip).Handled >= 3);
            await first.DisposeAsync();
            await Assert.That(first.Run.At("Sink")).IsEmpty();
        }

        await using var second = TestRun.Begin(text, time: time, state: In(temp));
        await Wait.Until(() => time.TimerCount >= 3);
        var right = second.Pipeline.Modules.Where(m => m.Verb == "Interval").ToList()[1];
        second.Pipeline.Inject(right, new Tick(103) { Payload = "order-7" });
        await Wait.Until(() => second.Run.At("Sink").OfType<Zipped>().Any());
        await Assert.That(((Tick)second.Run.At("Sink").OfType<Zipped>().Single().Left).Count).IsEqualTo(101);
    }

    [Test]
    public async Task Batch_saves_nothing_once_its_batch_has_gone_out()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var settings = In(temp);
        var crashed = Path.Combine(temp.Path, "crashed");
        const string text = """
            Interval 1d
                Where false
                    Batch 2
                        Sink
            """;
        await using (var first = TestRun.Begin(text, time: time, state: settings))
        {
            await Wait.Until(() => time.TimerCount >= 2);
            var batch = first.Pipeline.Modules.Single(m => m.Verb == "Batch");
            first.Pipeline.Inject(batch, new Tick(1) { Payload = "a" });
            await Wait.Until(() => first.Pipeline.GetStats(batch).Handled >= 1);
            await first.Pipeline.FlushStateAsync();
            first.Pipeline.Inject(batch, new Tick(2) { Payload = "b" });
            await Wait.Until(() => first.Run.At("Sink").OfType<Batched>().Any());
            await first.Pipeline.FlushStateAsync();
            CopyFolder(settings.Folder!, crashed);
        }
        PutBack(crashed, settings.Folder!);

        await using var second = TestRun.Begin(text, time: time, state: settings);
        await Wait.Until(() => time.TimerCount >= 2);
        var held = second.Pipeline.Modules.Single(m => m.Verb == "Batch");
        second.Pipeline.Inject(held, new Tick(3) { Payload = "c" });
        second.Pipeline.Inject(held, new Tick(4) { Payload = "d" });
        await Wait.Until(() => second.Run.At("Sink").OfType<Batched>().Any());
        await Assert.That(second.Run.At("Sink").OfType<Batched>().Single().Parents.Select(p => (string)((Tick)p).Payload!)).IsEquivalentTo(new[] { "c", "d" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Zip_waits_again_after_a_crash_with_what_was_waiting_without_a_lease()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var settings = In(temp);
        var crashed = Path.Combine(temp.Path, "crashed");
        // Each Interval's first tick waits too, by its own key; what's injected into one goes to Zip on its input.
        const string text = """
            + Interval 1d payload="left"
            + Interval 1d payload="right"
            Zip by msg.Payload
                Sink
            """;
        await using (var first = TestRun.Begin(text, time: time, state: settings))
        {
            await Wait.Until(() => time.TimerCount >= 3);
            var intervals = first.Pipeline.Modules.Where(m => m.Verb == "Interval").ToList();
            var zip = first.Pipeline.Modules.Single(m => m.Verb == "Zip");
            first.Pipeline.Inject(intervals[0], new Tick(101) { Payload = "order-7" });
            first.Pipeline.Inject(intervals[1], new Tick(102) { Payload = "order-8" });
            await Wait.Until(() => first.Pipeline.GetStats(zip).Handled >= 4);
            await first.Pipeline.FlushStateAsync();
            CopyFolder(settings.Folder!, crashed);
        }
        PutBack(crashed, settings.Folder!);

        await using var second = TestRun.Begin(text, time: time, state: settings);
        await Wait.Until(() => time.TimerCount >= 3);
        var right = second.Pipeline.Modules.Where(m => m.Verb == "Interval").ToList()[1];
        second.Pipeline.Inject(right, new Tick(103) { Payload = "order-7" });
        await Wait.Until(() => second.Run.At("Sink").OfType<Zipped>().Any());
        var zipped = second.Run.At("Sink").OfType<Zipped>().Single();
        await Assert.That(((Tick)zipped.Left).Count).IsEqualTo(101);
        await Assert.That(((Tick)zipped.Right).Count).IsEqualTo(103);
    }

    [Test]
    public async Task Without_saved_state_nothing_carries_over()
    {
        using var temp = new TemporaryFolder();
        const string text = "Numbers to=2\n    Enumerate \"Countries\" @state=none\n        Sink";
        _ = await TestRun.Start(text, state: In(temp));
        var second = await TestRun.Start(text, state: In(temp));
        await Assert.That(second.At("Sink").OfType<BookItem>().Select(b => b.Index)).IsEquivalentTo(new long[] { 0, 1 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task State_follows_its_module_when_the_text_changes_around_it()
    {
        using var temp = new TemporaryFolder();
        _ = await TestRun.Start("Numbers to=2\n    Enumerate \"Countries\"\n        Sink", state: In(temp));
        var second = await TestRun.Start("Numbers to=2\n    Where true\n        Enumerate \"Countries\"\n            Sink", state: In(temp));
        await Assert.That(second.At("Sink").OfType<BookItem>().Select(b => b.Index)).IsEquivalentTo(new long[] { 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Expect_remembers_its_keys_and_reports_one_that_went_missing_while_stopped()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        const string text = """
            Interval 1d
                Where false
                    Expect by msg.Payload every=15m
                        Sink
            """;
        await using (var first = TestRun.Begin(text, time: time, state: In(temp)))
        {
            await Wait.Until(() => time.TimerCount >= 2);
            var expect = first.Pipeline.Modules.Single(m => m.Verb == "Expect");
            first.Pipeline.Inject(expect, new Tick(1) { Payload = "bed-1" });
            await Wait.Until(() => first.Pipeline.GetStats(expect).Handled >= 1);
            time.Advance(5 * Minute);
        }
        time.Advance(20 * Minute);
        await using var second = TestRun.Begin(text, time: time, state: In(temp));
        await Wait.Until(() => time.TimerCount >= 3); // the store's, the Interval's, and Expect's, overdue
        time.Advance(TimeSpan.FromSeconds(1)); // the fake clock fires even an overdue timer only as it moves
        await Wait.Until(() => second.Run.At("Sink").OfType<Missing>().Any());
        var missing = second.Run.At("Sink").OfType<Missing>().Single();
        await Assert.That(missing.Key).IsEqualTo("bed-1");
        await Assert.That(missing.LastSeen).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Assert.That(missing.Due).IsEqualTo(FakeTime.Start.UtcDateTime + 15 * Minute);
        await Assert.That(((Tick)missing.Parent!).Payload).IsEqualTo("bed-1");
    }

    [Test]
    public async Task Expect_starts_afresh_when_its_key_changes()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        await using (var first = TestRun.Begin("Interval 1d\n    Where false\n        Expect by msg.Payload every=15m\n            Sink", time: time, state: In(temp)))
        {
            await Wait.Until(() => time.TimerCount >= 2);
            var expect = first.Pipeline.Modules.Single(m => m.Verb == "Expect");
            first.Pipeline.Inject(expect, new Tick(1) { Payload = "bed-1" });
            await Wait.Until(() => first.Pipeline.GetStats(expect).Handled >= 1);
        }
        time.Advance(20 * Minute);
        await using var second = TestRun.Begin("Interval 1d\n    Where false\n        Expect by msg.Count every=15m\n            Sink", time: time, state: In(temp));
        await Wait.Until(() => second.Run.Notices.Any(n => n.Contains("dropped", StringComparison.Ordinal)));
        await Task.Delay(100);
        await Assert.That(second.Run.At("Sink").OfType<Missing>()).IsEmpty();
    }

    [Test]
    public async Task Restored_timers_wait_for_the_clock_to_be_synchronised()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        var synchronised = true;
        await using (var first = TestRun.Begin("Interval 1m\n    Sink", time: time, state: In(temp, () => synchronised)))
            await Wait.Until(() => Ticks(first.Run).Count >= 1);
        time.Advance(5.5 * Minute);
        synchronised = false;
        await using var second = TestRun.Begin("Interval 1m\n    Sink", time: time, state: In(temp, () => synchronised));
        await Wait.Until(() => second.Run.Notices.Any(n => n.Contains("isn't synchronised", StringComparison.Ordinal)));
        await Task.Delay(200);
        await Assert.That(Ticks(second.Run)).IsEmpty();
        synchronised = true;
        await Wait.Until(() => Ticks(second.Run).Count >= 1);
        await Assert.That(Ticks(second.Run)[0]).IsEqualTo(6);
    }

    [Test]
    public async Task A_second_run_of_the_same_pipeline_is_refused_its_state()
    {
        using var temp = new TemporaryFolder();
        await using var first = TestRun.Begin("Interval 1m\n    Sink", state: In(temp));
        await Wait.Until(() => Ticks(first.Run).Count >= 1);
        await Assert.That(() => StateFolder.Open(In(temp).Folder!)).Throws<StateFolderLockedException>();
    }
}

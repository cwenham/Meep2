using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The Watch verb (watch.md, Q469–Q478).</summary>
public class WatchTests
{
    private static IReadOnlyList<FileEvent> Events(TestRun.Running running) => [.. running.Run.At("Sink").OfType<FileEvent>()];

    // Moved in whole, as a file seen between being made and being written would be two events on a busy machine.
    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var made = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(made, text);
        File.Move(made, path);
        return path;
    }

    [Test]
    public async Task Existing_files_are_found_when_it_starts_and_only_those_the_pattern_matches()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a.txt"), "a");
        Write(Path.Combine(folder.Path, "deep", "er", "b.txt"), "bb");
        Write(Path.Combine(folder.Path, "c.md"), "c");
        Write(Path.Combine(folder.Path, ".hidden", "d.txt"), "d");
        Write(Path.Combine(folder.Path, ".e.txt"), "e");

        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}/**/*.txt' existing=true settle=20ms
                Sink
            """);

        await Wait.Until(() => Events(running).Count >= 2);
        await Task.Delay(100);
        var events = Events(running);
        await Assert.That(events.Select(e => e.Relative)).IsEquivalentTo(new[] { "a.txt", "deep/er/b.txt" });
        await Assert.That(events.All(e => e.Event == FileEventKind.Found && e.IsFound)).IsTrue();
        await Assert.That(events.Single(e => e.Name == "b.txt").Size).IsEqualTo(2);
    }

    [Test]
    public async Task Without_existing_files_already_there_are_quiet()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a.txt"), "a");

        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' settle=20ms
                Sink
            """);

        await running.Quiet();
        var created = Write(Path.Combine(folder.Path, "b.txt"), "b");
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(200);
        await Assert.That(Events(running).Select(e => (e.Event, e.Path))).IsEquivalentTo(new[] { (FileEventKind.Created, created) });
    }

    [Test]
    public async Task A_file_can_be_given_longer_to_settle_than_a_timer_can_wait()
    {
        using var folder = new TemporaryFolder();
        var time = new FakeTime();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' settle=60d max-wait=60d
                Sink
            """, time: time);
        await running.Quiet();

        Write(Path.Combine(folder.Path, "a.txt"), "a");
        await Wait.Until(() => time.TimerCount >= 1);
        await Task.Delay(300); // for any more the system says of it
        time.Advance(TimeSpan.FromDays(59));
        await Task.Delay(100);
        await Assert.That(running.Run.At("Sink")).IsEmpty();
        time.Advance(TimeSpan.FromDays(1));
        await Wait.Until(() => Events(running).Count >= 1);
        await Assert.That(running.Run.At("Sink").OfType<ErrorMessage>()).IsEmpty();
    }

    [Test]
    public async Task A_poll_can_be_further_off_than_a_timer_can_wait()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' settle=10ms poll=60d
                Sink
            """);
        await running.Quiet();
        Write(Path.Combine(folder.Path, "a.txt"), "a");
        await Wait.Until(() => Events(running).Count >= 1);
        await Assert.That(running.Run.At("Sink").OfType<ErrorMessage>()).IsEmpty();
    }

    [Test]
    public async Task A_file_created_changed_and_deleted_is_reported_once_for_each()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}/*.log' settle=100ms
                Sink
            """);
        await running.Quiet();

        var path = Write(Path.Combine(folder.Path, "app.log"), "one\n");
        await Wait.Until(() => Events(running).Count >= 1);
        File.AppendAllText(path, "two\n");
        await Wait.Until(() => Events(running).Count >= 2);
        File.Delete(path);
        await Wait.Until(() => Events(running).Count >= 3);
        await Task.Delay(300);

        var events = Events(running);
        await Assert.That(events.Select(e => e.Event)).IsEquivalentTo(new[] { FileEventKind.Created, FileEventKind.Changed, FileEventKind.Deleted }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(events[1].Size).IsEqualTo(8);
        await Assert.That(events[2].Size).IsEqualTo(8);
        await Assert.That(events[2].IsDeleted).IsTrue();
    }

    [Test]
    public async Task A_burst_of_writes_settles_into_one_event()
    {
        using var folder = new TemporaryFolder();
        var path = Write(Path.Combine(folder.Path, "chat.jsonl"), "{}\n");
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}/*.jsonl' settle=300ms
                Sink
            """);
        await running.Quiet();

        for (var i = 0; i < 10; i++)
        {
            File.AppendAllText(path, "{}\n");
            await Task.Delay(20);
        }
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(600);

        var events = Events(running);
        await Assert.That(events.Count).IsEqualTo(1);
        await Assert.That(events[0].Event).IsEqualTo(FileEventKind.Changed);
        await Assert.That(events[0].Size).IsEqualTo(33);
    }

    [Test]
    public async Task A_file_that_never_goes_quiet_is_reported_by_max_wait()
    {
        using var folder = new TemporaryFolder();
        var path = Write(Path.Combine(folder.Path, "busy.log"), "");
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}/busy.log' settle=500ms max-wait=300ms
                Sink
            """);
        await running.Quiet();

        var until = DateTime.UtcNow + Wait.Limit;
        while (DateTime.UtcNow < until && Events(running).Count == 0)
        {
            File.AppendAllText(path, "x");
            await Task.Delay(50);
        }

        await Assert.That(Events(running)).IsNotEmpty();
    }

    [Test]
    public async Task A_folder_moved_in_reports_its_files_and_one_moved_away_deletes_them()
    {
        using var folder = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        Write(Path.Combine(elsewhere.Path, "project", "one.jsonl"), "1");
        Write(Path.Combine(elsewhere.Path, "project", "two.jsonl"), "2");
        var watched = Path.Combine(folder.Path, "projects");
        Directory.CreateDirectory(watched);

        await using var running = TestRun.Begin($$"""
            Watch '{{watched}}/**/*.jsonl' settle=50ms
                Sink
            """);
        await running.Quiet();

        Directory.Move(Path.Combine(elsewhere.Path, "project"), Path.Combine(watched, "project"));
        await Wait.Until(() => Events(running).Count >= 2);
        Directory.Move(Path.Combine(watched, "project"), Path.Combine(elsewhere.Path, "back"));
        await Wait.Until(() => Events(running).Count >= 4);

        var events = Events(running);
        await Assert.That(events.Take(2).Select(e => (e.Event, e.Relative))).IsEquivalentTo(new[] { (FileEventKind.Created, "project/one.jsonl"), (FileEventKind.Created, "project/two.jsonl") });
        await Assert.That(events.Skip(2).Select(e => (e.Event, e.Relative))).IsEquivalentTo(new[] { (FileEventKind.Deleted, "project/one.jsonl"), (FileEventKind.Deleted, "project/two.jsonl") });
    }

    [Test]
    public async Task A_folder_that_isnt_there_fails_at_start()
    {
        using var folder = new TemporaryFolder();
        var missing = Path.Combine(folder.Path, "missing");
        var run = await TestRun.Start($$"""
            Watch '{{missing}}/*.txt'
                Sink @errors
            """);

        var error = run.At("Sink").OfType<ErrorMessage>().Single();
        await Assert.That(error.Error).Contains($"the folder {missing} isn't there");
    }

    [Test]
    public async Task Poll_finds_what_happened_without_events()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' settle=10ms poll=200ms
                Sink
            """);
        await running.Quiet();

        Write(Path.Combine(folder.Path, "a.txt"), "a");
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(500);

        // Poll looks at every file again, but reports only what changed.
        await Assert.That(Events(running).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Hidden_files_are_watched_with_hidden_true()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, ".config", "a.txt"), "a");
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' existing=true hidden=true settle=10ms
                Sink
            """);

        await Wait.Until(() => Events(running).Count >= 1);
        await Assert.That(Events(running)[0].Relative).IsEqualTo(".config/a.txt");
    }

    [Test]
    public async Task Files_the_pipeline_may_not_read_are_left_out()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "open", "a.txt"), "a");
        Write(Path.Combine(folder.Path, "closed", "b.txt"), "b");

        await using var running = TestRun.Begin($$"""
            #holds "meep.files.read:{{folder.Path}}/open/**" "meep.files.read:{{folder.Path}}"
            Watch '{{folder.Path}}/**/*.txt' existing=true settle=10ms
                Sink
            """);
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(200);

        await Assert.That(Events(running).Select(e => e.Relative)).IsEquivalentTo(new[] { "open/a.txt" });
    }

    [Test]
    public async Task A_folder_the_pipeline_may_not_read_isnt_watched()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a.txt"), "a");
        var run = await TestRun.Start($$"""
            #holds "meep.files.read:/nowhere/**"
            Watch '{{folder.Path}}' existing=true
                Sink @errors
            """);

        var denied = run.At("Sink").OfType<PermissionDenied>().Single();
        await Assert.That(denied.Error).Contains("meep.files.read");
    }

    [Test]
    public async Task Past_its_limit_it_says_so_once()
    {
        using var folder = new TemporaryFolder();
        for (var i = 0; i < 4; i++)
            Write(Path.Combine(folder.Path, $"{i}.txt"), "x");
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' existing=true limit=2 settle=10ms
                Sink
            """);

        await Wait.Until(() => running.Run.At("Sink").Count >= 3);
        await Task.Delay(200);
        await Assert.That(Events(running).Count).IsEqualTo(2);
        var error = running.Run.At("Sink").OfType<ErrorMessage>().Single();
        await Assert.That(error.Error).StartsWith("Watch is already watching 2 files, its limit");
    }

    [Test]
    public async Task Its_events_can_be_chosen_by_name()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}' settle=20ms
                Where msg.Event == deleted
                    Sink
            """);
        await running.Quiet();

        var path = Write(Path.Combine(folder.Path, "a.txt"), "a");
        var where = running.Pipeline.Modules.Single(m => m.Verb == "Where");
        await Wait.Until(() => running.Pipeline.GetStats(where).Handled >= 1); // the Created, which goes no further
        File.Delete(path);
        await Wait.Until(() => Events(running).Count >= 1);
        await Assert.That(Events(running).Single().Event).IsEqualTo(FileEventKind.Deleted);
    }

    // existing=changed (changed.md, Q693–Q700, Q706).

    private static StateSettings Saved(TemporaryFolder state) => new()
    {
        Folder = Path.Combine(state.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = () => true,
    };

    // Runs a pipeline until its Watch has said all it will of the files there at the start, and gives what it said.
    private static async Task<IReadOnlyList<(FileEventKind Event, string Relative)>> AtStart(string text, StateSettings? state, int expected, TimeProvider? time = null)
    {
        await using var running = TestRun.Begin(text, state: state, time: time);
        await Wait.Until(() => Events(running).Count >= expected);
        await Task.Delay(150);
        return [.. Events(running).Select(e => (e.Event, e.Relative))];
    }

    [Test]
    public async Task Existing_changed_reports_only_what_differs_from_the_last_run()
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        foreach (var name in new[] { "same", "longer", "touched", "gone" })
            Write(Path.Combine(folder.Path, name), "x");
        var text = $"Watch '{folder.Path}' existing=changed settle=10ms\n    Sink";

        var first = await AtStart(text, Saved(state), 4);
        await Assert.That(first).IsEquivalentTo(new[] { (FileEventKind.Found, "gone"), (FileEventKind.Found, "longer"), (FileEventKind.Found, "same"), (FileEventKind.Found, "touched") });

        File.AppendAllText(Path.Combine(folder.Path, "longer"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(folder.Path, "touched"), DateTime.UtcNow.AddMinutes(-5));
        File.Delete(Path.Combine(folder.Path, "gone"));
        Write(Path.Combine(folder.Path, "new"), "x");
        var second = await AtStart(text, Saved(state), 4);
        await Assert.That(second).IsEquivalentTo(new[] { (FileEventKind.Changed, "longer"), (FileEventKind.Changed, "touched"), (FileEventKind.Deleted, "gone"), (FileEventKind.Found, "new") });

        // Everything is remembered now, and the one that went is forgotten.
        await Assert.That(await AtStart(text, Saved(state), 0)).IsEmpty();
    }

    [Test]
    public async Task What_happens_while_it_runs_is_remembered_too()
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        var kept = Write(Path.Combine(folder.Path, "kept"), "x");
        var gone = Write(Path.Combine(folder.Path, "gone"), "x");
        var text = $"Watch '{folder.Path}' existing=changed settle=10ms\n    Sink";
        await using (var running = TestRun.Begin(text, state: Saved(state)))
        {
            await Wait.Until(() => Events(running).Count >= 2);
            await Task.Delay(100);
            File.AppendAllText(kept, "x");
            File.Delete(gone);
            await Wait.Until(() => Events(running).Count >= 4);
        }
        await Assert.That(await AtStart(text, Saved(state), 0)).IsEmpty();
    }

    [Test]
    [Arguments("Boom")]
    [Arguments("Boom\n        Sink as Handled @errors")]
    public async Task A_file_whose_work_failed_is_reported_again_at_the_next_start(string work)
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a"), "x");
        var text = $"Watch '{folder.Path}' existing=changed settle=10ms\n    {work}\n    Sink";
        for (var i = 0; i < 2; i++)
            await Assert.That(await AtStart(text, Saved(state), 1)).IsEquivalentTo(new[] { (FileEventKind.Found, "a") });
    }

    [Test]
    public async Task Files_the_pattern_no_longer_matches_are_kept_for_a_while_and_not_said_to_be_deleted()
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a.txt"), "x");
        string Text(string pattern) => $"Watch '{folder.Path}/{pattern}' existing=changed settle=10ms\n    Sink";
        var later = new LaterTime(TimeSpan.Zero);

        await Assert.That(await AtStart(Text("*.txt"), Saved(state), 1)).IsEquivalentTo(new[] { (FileEventKind.Found, "a.txt") });
        await Assert.That(await AtStart(Text("*.text"), Saved(state), 0)).IsEmpty();
        await Assert.That(await AtStart(Text("*.txt"), Saved(state), 0)).IsEmpty(); // put right, and still remembered

        await Assert.That(await AtStart(Text("*.text"), Saved(state), 0)).IsEmpty();
        later.By = TimeSpan.FromDays(31);
        await Assert.That(await AtStart(Text("*.text"), Saved(state), 0, later)).IsEmpty(); // forgotten here
        await Assert.That(await AtStart(Text("*.txt"), Saved(state), 1, later)).IsEquivalentTo(new[] { (FileEventKind.Found, "a.txt") });
    }

    [Test]
    public async Task Without_saved_state_it_says_it_remembers_nothing_between_runs()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($"Watch '{folder.Path}' existing=changed settle=10ms\n    Sink");
        await Wait.Until(() => !running.Run.Notices.IsEmpty);
        await Assert.That(running.Run.Notices.Single()).Contains("remembers nothing between runs without saved state");
    }

    [Test]
    public async Task Existing_changed_isnt_for_a_pipeline_that_merges()
    {
        using var folder = new TemporaryFolder();
        string Text(string existing) => $"defaults\n    merge = on\n\nWatch '{folder.Path}' existing={existing}\n    Sink";
        var refused = await TestRun.Start(Text("changed"), run: false);
        var local = await TestRun.Start(Text("changed @state=local"), run: false);
        var plain = await TestRun.Start(Text("true"), run: false);
        await Assert.That(refused.Diagnostics).Contains("Watch keeps state that can't merge");
        await Assert.That(local.Diagnostics).IsEqualTo("");
        await Assert.That(plain.Diagnostics).IsEqualTo("");
    }

    [Test]
    public async Task Existing_is_false_true_or_changed()
    {
        var run = await TestRun.Start("Watch '/tmp' existing=sometimes\n    Sink", run: false);
        await Assert.That(run.Diagnostics).Contains("existing needs one of: false, true, changed.");
    }

    [Test]
    public async Task An_edit_while_it_runs_doesnt_report_what_it_knows_again()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "a"), "x");
        string Text(string settle) => $"Watch '{folder.Path}' existing=changed settle={settle}\n    Hold '' for=1ms\n        Sink";
        await using var live = TestRun.BeginLive(Text("10ms"));
        await Wait.Until(() => live.Run.At("Sink").Count >= 1);
        var change = await live.Pipeline.ChangeAsync(Text("20ms"));
        await Assert.That(string.Join("\n", change.Diagnostics)).IsEqualTo("");
        await Task.Delay(200);
        await Assert.That(string.Join("; ", live.Run.At("Sink").OfType<FileEvent>().Select(e => $"{e.Event} {e.Name}"))).IsEqualTo("Found a");
        Write(Path.Combine(folder.Path, "b"), "x");
        await Wait.Until(() => live.Run.At("Sink").Count >= 2);
    }

    // The system's clock, some time later.
    private sealed class LaterTime(TimeSpan by) : TimeProvider
    {
        public TimeSpan By { get; set; } = by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + By;
    }

    [Test]
    [Arguments("/data/**/*.jsonl", "/data", true)]
    [Arguments("/data/*.txt", "/data", false)]
    [Arguments("/data/*/notes.md", "/data", true)]
    [Arguments("/data/a?c/**", "/data", true)]
    public async Task A_pattern_is_watched_from_its_fixed_start(string written, string root, bool recursive)
    {
        var pattern = WatchPattern.Parse(written, hidden: false);
        await Assert.That(pattern.Root).IsEqualTo(root);
        await Assert.That(pattern.Recursive).IsEqualTo(recursive);
    }

    [Test]
    public async Task A_path_without_wildcards_is_a_folder_or_one_file()
    {
        using var folder = new TemporaryFolder();
        var asFolder = WatchPattern.Parse(folder.Path, hidden: false);
        var asFile = WatchPattern.Parse(Path.Combine(folder.Path, ".settings"), hidden: false);

        await Assert.That(asFolder.Root).IsEqualTo(folder.Path);
        await Assert.That(asFolder.Matches(Path.Combine(folder.Path, "a", "b.txt"))).IsTrue();
        await Assert.That(asFile.Root).IsEqualTo(folder.Path);
        await Assert.That(asFile.Matches(Path.Combine(folder.Path, ".settings"))).IsTrue();
        await Assert.That(asFile.Matches(Path.Combine(folder.Path, "other"))).IsFalse();
    }

    [Test]
    public async Task A_path_settles_after_quiet_or_at_most_max_wait()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var settling = new SettlingPaths(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));

        settling.Mark("a", start);
        settling.Mark("a", start.AddSeconds(0.5));
        await Assert.That(settling.TakeDue(start.AddSeconds(1.2))).IsEmpty();
        await Assert.That(settling.NextDue()).IsEqualTo(start.AddSeconds(1.5));

        for (var t = 1.0; t < 3; t += 0.5)
            settling.Mark("a", start.AddSeconds(t));
        await Assert.That(settling.NextDue()).IsEqualTo(start.AddSeconds(3));
        await Assert.That(settling.TakeDue(start.AddSeconds(3))).IsEquivalentTo(new[] { "a" });
        await Assert.That(settling.Count).IsEqualTo(0);
    }
}

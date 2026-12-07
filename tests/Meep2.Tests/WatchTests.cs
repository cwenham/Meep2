using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The Watch verb (watch.md, Q469–Q478).</summary>
public class WatchTests
{
    private static IReadOnlyList<FileEvent> Events(TestRun.Running running) => [.. running.Run.At("Sink").OfType<FileEvent>()];

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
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
        await Assert.That(events.All(e => e.Event == FileEvents.Found && e.IsFound)).IsTrue();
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

        await Task.Delay(300);
        var created = Write(Path.Combine(folder.Path, "b.txt"), "b");
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(200);
        await Assert.That(Events(running).Select(e => (e.Event, e.Path))).IsEquivalentTo(new[] { (FileEvents.Created, created) });
    }

    [Test]
    public async Task A_file_created_changed_and_deleted_is_reported_once_for_each()
    {
        using var folder = new TemporaryFolder();
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}/*.log' settle=100ms
                Sink
            """);
        await Task.Delay(300);

        var path = Write(Path.Combine(folder.Path, "app.log"), "one\n");
        await Wait.Until(() => Events(running).Count >= 1);
        File.AppendAllText(path, "two\n");
        await Wait.Until(() => Events(running).Count >= 2);
        File.Delete(path);
        await Wait.Until(() => Events(running).Count >= 3);
        await Task.Delay(300);

        var events = Events(running);
        await Assert.That(events.Select(e => e.Event)).IsEquivalentTo(new[] { FileEvents.Created, FileEvents.Changed, FileEvents.Deleted }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
        await Task.Delay(300);

        for (var i = 0; i < 10; i++)
        {
            File.AppendAllText(path, "{}\n");
            await Task.Delay(20);
        }
        await Wait.Until(() => Events(running).Count >= 1);
        await Task.Delay(600);

        var events = Events(running);
        await Assert.That(events.Count).IsEqualTo(1);
        await Assert.That(events[0].Event).IsEqualTo(FileEvents.Changed);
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
        await Task.Delay(300);

        var until = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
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
        await Task.Delay(300);

        Directory.Move(Path.Combine(elsewhere.Path, "project"), Path.Combine(watched, "project"));
        await Wait.Until(() => Events(running).Count >= 2);
        Directory.Move(Path.Combine(watched, "project"), Path.Combine(elsewhere.Path, "back"));
        await Wait.Until(() => Events(running).Count >= 4);

        var events = Events(running);
        await Assert.That(events.Take(2).Select(e => (e.Event, e.Relative))).IsEquivalentTo(new[] { (FileEvents.Created, "project/one.jsonl"), (FileEvents.Created, "project/two.jsonl") });
        await Assert.That(events.Skip(2).Select(e => (e.Event, e.Relative))).IsEquivalentTo(new[] { (FileEvents.Deleted, "project/one.jsonl"), (FileEvents.Deleted, "project/two.jsonl") });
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
        await Task.Delay(300);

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
                Where msg.Event == "Deleted"
                    Sink
            """);
        await Task.Delay(300);

        var path = Write(Path.Combine(folder.Path, "a.txt"), "a");
        await Task.Delay(300);
        File.Delete(path);
        await Wait.Until(() => Events(running).Count >= 1);
        await Assert.That(Events(running).Single().Event).IsEqualTo(FileEvents.Deleted);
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

using System.Text.Json;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Watch taking messages (changed.md, Q791–Q795).</summary>
public class FedWatchTests
{
    private static IReadOnlyList<FileEvent> Events(TestRun run) => [.. run.At("Sink").OfType<FileEvent>()];

    private static string Errors(TestRun run) =>
        string.Join("\n", run.At("Sink").OfType<ErrorMessage>().Concat(run.Unhandled).Select(e => e.Error));

    // Moved in whole, as a file seen between being made and being written would be two events on a busy machine.
    private static string Write(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var made = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(made, "x");
        File.Move(made, path);
        return path;
    }

    private static string Told(TestRun run) => string.Join(", ", Events(run).Select(e => e.Name));

    private static StateSettings Saved(TemporaryFolder state) => new()
    {
        Folder = Path.Combine(state.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = () => true,
    };

    private static JsonMessage Json(object value) => new(JsonSerializer.SerializeToElement(value));

    // Sends a message to the pipeline's Watch, holding what the pipeline does, or nothing.
    private static void Tell(Pipeline pipeline, Message message, bool trusted = true) =>
        pipeline.Inject(pipeline.Modules.First(m => m.Verb == "Watch"), message, trusted ? pipeline.OwnCredential : null);

    // A Watch fed with JSON: nothing at first, as the one message asks for nothing.
    private static string Pipe(string watch) => $"Prose '{{}}'\n    Extract '$'\n        Watch {watch} settle=10ms\n            Sink";

    [Test]
    public async Task A_message_adds_a_path_and_its_events_descend_from_it()
    {
        using var folder = new TemporaryFolder();
        var there = Write(folder.Path, "there.txt");
        await using var running = TestRun.Begin($"""
            Say "{folder.Path}" as Asked
                Watch add=msg.Text existing=true settle=10ms
                    Sink
            """);
        await Wait.Until(() => Events(running.Run).Count >= 1);
        var added = Write(folder.Path, "added.txt"); // the source has finished, and Watch holds the pipeline open
        await Wait.Until(() => Events(running.Run).Count >= 2);

        await Assert.That(running.Run.Diagnostics).IsEqualTo("");
        await Assert.That(Events(running.Run).Select(e => (e.Event, e.Path))).IsEquivalentTo(new[] { (FileEventKind.Found, there), (FileEventKind.Created, added) });
        await Assert.That(Events(running.Run).All(e => e.Parent is Said && e.Fam["Asked"] is Said)).IsTrue();
    }

    [Test]
    public async Task A_path_of_its_own_is_watched_from_the_start_and_trusted_as_a_sources_is()
    {
        using var folder = new TemporaryFolder();
        Write(folder.Path, "a");
        await using var running = TestRun.Begin(Pipe($"'{folder.Path}' add=msg.Add existing=true"));
        await Wait.Until(() => Events(running.Run).Count >= 1);
        await Assert.That(Events(running.Run)[0].Parent).IsTypeOf<VerifiedMessage>();
    }

    [Test]
    public async Task One_message_can_do_several_things_and_nothing_with_what_it_hasnt_got()
    {
        using var own = new TemporaryFolder();
        using var one = new TemporaryFolder();
        using var two = new TemporaryFolder();
        Write(one.Path, "1");
        Write(two.Path, "2");
        await using var running = TestRun.Begin(Pipe($"'{own.Path}' existing=true add=msg.Folders remove=msg.Dropped"));
        await Task.Delay(100);

        Tell(running.Pipeline, Json(new { Folders = new[] { one.Path, two.Path } }));
        await Wait.Until(() => Events(running.Run).Count >= 2);
        Tell(running.Pipeline, Json(new { Dropped = one.Path }));
        Tell(running.Pipeline, Json(new { Other = 1 }));
        await Task.Delay(100);
        Write(one.Path, "3");
        Write(two.Path, "4");
        await Wait.Until(() => Events(running.Run).Count >= 3);
        await Task.Delay(200);

        await Assert.That(Errors(running.Run)).IsEqualTo("");
        await Assert.That(Events(running.Run).Select(e => e.Name)).IsEquivalentTo(new[] { "1", "2", "4" });
    }

    [Test]
    public async Task Files_marked_done_arent_reported_until_they_change_and_not_done_are_at_once()
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        var a = Write(folder.Path, "a");
        var b = Write(folder.Path, "b");
        var c = Write(folder.Path, "c");
        await using (var running = TestRun.Begin(Pipe($"'{state.Path}/none*' existing=changed add=msg.Add done=msg.Done not-done=msg.Redo"), state: Saved(state)))
        {
            // a is done as it is, b as it was before it changed, and c not at all.
            Tell(running.Pipeline, Json(new { Add = folder.Path, Done = new object[] { a, new { Path = b, Size = 99, Modified = "2020-01-01T00:00:00Z" } } }));
            await Wait.Until(() => Events(running.Run).Count >= 2);
            await Assert.That(Errors(running.Run)).IsEqualTo("");
            await Assert.That(Events(running.Run).Select(e => (e.Event, e.Path))).IsEquivalentTo(new[] { (FileEventKind.Changed, b), (FileEventKind.Found, c) });

            Tell(running.Pipeline, Json(new { Redo = a }));
            await Wait.Until(() => Events(running.Run).Count >= 3);
            await Assert.That(Events(running.Run)[^1]).Member(e => e.Event, e => e.IsEqualTo(FileEventKind.Found)).And.Member(e => e.Path, p => p.IsEqualTo(a));
        }
    }

    [Test]
    public async Task A_message_naming_a_path_it_may_not_read_is_refused_whole()
    {
        using var open = new TemporaryFolder();
        using var own = new TemporaryFolder();
        Write(open.Path, "a");
        await using var running = TestRun.Begin(Pipe($"'{own.Path}' existing=true add=msg.Add"));
        await Task.Delay(100);
        Tell(running.Pipeline, Json(new { Add = open.Path }), trusted: false);
        await Wait.Until(() => running.Run.At("Sink").OfType<PermissionDenied>().Any());
        await Task.Delay(100);
        await Assert.That(Events(running.Run)).IsEmpty();
    }

    [Test]
    public async Task What_a_message_added_is_watched_again_after_a_restart_if_its_credential_still_allows_it()
    {
        using var lab = await GateLab.CreateAsync("meep.files.read");
        using var folder = new TemporaryFolder();
        using var own = new TemporaryFolder();
        using var state = new TemporaryFolder();
        Write(folder.Path, "a");
        // Only alice's credential lets the folder be read: what comes from the Read is trusted with nothing else.
        string Text(string credential) => $"""
            Read "{credential}" @trust=none
                Verify bearer=true
                    Where msg.Success
                        Watch '{own.Path}' existing=changed add='{folder.Path}' settle=10ms
                            Sink
            """;
        var nobody = Write(own.Path, ".nobody");
        async Task<TestRun> RunAsync(string credential, int expected)
        {
            await using var running = TestRun.Begin(Text(credential), trust: TrustStoreSource.Of(lab.Store()), state: Saved(state));
            await Wait.Until(() => Events(running.Run).Count >= expected);
            await Task.Delay(300);
            return running.Run;
        }

        var first = await RunAsync(lab.File, 1);
        await Assert.That(Errors(first)).IsEqualTo("");
        await Assert.That(Events(first).Select(e => e.Name)).IsEquivalentTo(new[] { "a" });

        // Nothing adds it this time: it's taken back from what was saved.
        Write(folder.Path, "b");
        var second = await RunAsync(nobody, 1);
        await Assert.That(string.Join("\n", second.Notices)).DoesNotContain("no longer watches");
        await Assert.That(Events(second).Select(e => e.Name)).IsEquivalentTo(new[] { "b" });

        lab.Lab.Folder.Revoke(Revocation.Of(lab.Credential), "alice's");
        Write(folder.Path, "c");
        var third = await RunAsync(nobody, 0);
        await Assert.That(string.Join("\n", third.Notices)).Contains($"no longer watches {folder.Path}, which a message added in an earlier run");
        await Assert.That(Events(third)).IsEmpty();
    }

    [Test]
    public async Task It_watches_from_the_start_though_no_message_ever_comes()
    {
        using var folder = new TemporaryFolder();
        Write(folder.Path, "a");
        for (var i = 0; i < 20; i++)
        {
            await using var running = TestRun.Begin($"Numbers to=0\n    Where msg.Value > 5\n        Watch '{folder.Path}' add=msg.Value existing=true settle=10ms\n            Sink");
            await Wait.Until(() => Events(running.Run).Count >= 1);
        }
    }

    [Test]
    public async Task A_Watch_keeps_its_memory_as_it_starts_or_stops_taking_messages()
    {
        using var folder = new TemporaryFolder();
        using var state = new TemporaryFolder();
        Write(folder.Path, "a");
        var alone = $"Watch '{folder.Path}' existing=changed settle=10ms\n    Sink";
        var fed = Pipe($"'{folder.Path}' existing=changed add=msg.Add");
        await using (var live = TestRun.BeginLive(alone, state: Saved(state)))
        {
            await Wait.Until(() => Events(live.Run).Count >= 1);
            var change = await live.Pipeline.ChangeAsync(fed);
            await Assert.That(string.Join("\n", change.Diagnostics)).IsEqualTo("");
            await Assert.That(live.Pipeline.Pipeline.Modules.Single(m => m.Verb == "Watch").Inflection).IsEqualTo("Fed");
            await Task.Delay(200);
            await Assert.That(Told(live.Run)).IsEqualTo("a");
            Write(folder.Path, "b");
            await Wait.Until(() => Events(live.Run).Count >= 2);

            // And back again.
            await live.Pipeline.ChangeAsync(alone);
            await Assert.That(live.Pipeline.Pipeline.Modules.Single(m => m.Verb == "Watch").Inflection).IsEqualTo("Watch");
            await Task.Delay(200);
            await Assert.That(Told(live.Run)).IsEqualTo("a, b");
        }
        await using (var running = TestRun.Begin(alone, state: Saved(state)))
        {
            await Task.Delay(300);
            await Assert.That(Events(running.Run)).IsEmpty();
        }
    }

    [Test]
    public async Task It_lets_the_pipeline_finish_once_it_has_nothing_to_watch()
    {
        using var folder = new TemporaryFolder();
        var asked = JsonSerializer.Serialize(new object[] { new { Add = folder.Path }, new { Drop = folder.Path } });
        var run = await TestRun.Start($"Prose '{asked}'\n    Extract '$[*]'\n        Watch add=msg.Add remove=msg.Drop settle=10ms\n            Sink"); // waits for it to halt
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Errors(run)).IsEqualTo("");
    }

    [Test]
    [Arguments("Watch '/tmp'", "takes messages here, so it needs add=")]
    [Arguments("Watch existing=true remove=msg.Text", "has nothing to watch")]
    [Arguments("Watch add=msg.Text done=msg.Text", "done= and not-done= need it")]
    [Arguments("Watch add=msg.Txt", "Txt")]
    public async Task Mistakes_are_reported_when_it_loads(string watch, string problem)
    {
        var run = await TestRun.Start($"Say \"a\"\n    {watch}\n        Sink", run: false);
        await Assert.That(run.Diagnostics).Contains(problem);
    }

    [Test]
    public async Task At_the_start_of_a_line_its_a_source_and_needs_a_path()
    {
        var run = await TestRun.Start("Watch existing=true\n    Sink", run: false);
        await Assert.That(run.Diagnostics).Contains("path");
    }

    [Test]
    public async Task Plus_lines_feed_it_too()
    {
        using var one = new TemporaryFolder();
        using var two = new TemporaryFolder();
        Write(one.Path, "1");
        Write(two.Path, "2");
        await using var running = TestRun.Begin($"""
            + Say "{one.Path}"
            + Say "{two.Path}"
            Watch add=msg.Text existing=true settle=10ms
                Sink
            """);
        await Wait.Until(() => Events(running.Run).Count >= 2);
        await Assert.That(Events(running.Run).Select(e => e.Name)).IsEquivalentTo(new[] { "1", "2" });
    }

    // The two small extras: Fetch with no address, and meep.stat (changed.md, Q792).

    [Test]
    public async Task Fetch_with_no_address_reads_the_file_an_event_names_and_nothing_for_one_deleted()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder.Path, "a.txt");
        await using var running = TestRun.Begin($"""
            Watch "{folder.Path}" existing=true settle=10ms
                Fetch
                    Sink as Read
                Sink
            """);
        await Wait.Until(() => running.Run.At("Read").Count >= 1);
        File.Delete(path);
        await Wait.Until(() => Events(running.Run).Count >= 2);
        await Task.Delay(100);

        await Assert.That(running.Run.At("Read").Single()).IsTypeOf<FileText>().And.Member(f => f!.Path, p => p.IsEqualTo(path)).And.Member(f => f!.Text, t => t.IsEqualTo("x"));
        await Assert.That(running.Run.At("Read").Single().Parent).IsTypeOf<FileEvent>();
        await Assert.That(running.Run.Unhandled).IsEmpty();
    }

    [Test]
    public async Task Fetch_with_no_address_keeps_to_its_root()
    {
        using var folder = new TemporaryFolder();
        using var other = new TemporaryFolder();
        Write(folder.Path, "a.txt");
        await using var running = TestRun.Begin($"Watch '{folder.Path}' existing=true settle=10ms\n    Fetch root='{other.Path}'\n        Sink");
        await Wait.Until(() => running.Run.At("Sink").Count > 0);
        await Assert.That(Errors(running.Run)).Contains("is outside");
    }

    [Test]
    public async Task Fetch_with_no_address_is_only_for_a_FileEvent()
    {
        var run = await TestRun.Start("Say \"a\"\n    Fetch\n        Sink", run: false);
        await Assert.That(run.Diagnostics).Contains("Fetch needs a value after its name, for its url.");
    }

    [Test]
    public async Task A_script_can_say_whats_at_a_path_and_Watch_can_take_it_as_done()
    {
        using var folder = new TemporaryFolder();
        var path = Write(folder.Path, "a.txt");
        await using var running = TestRun.Begin($$"""
            Say "{{path}}, {{folder.Path}}, {{path}}.none"
                Run holds="meep.files.read" as Stat
                    script = lua:
                        local there = meep.stat(msg.Text)
                        return there and { There = there, Size = there.Size, IsFolder = there.IsFolder } or { Nothing = true }
                    Sink as Said
                    Watch "{{folder.Path}}/none*" add=msg.Add done=msg.There existing=changed settle=10ms
                        Sink
            """);
        await Wait.Until(() => running.Run.At("Said").Count >= 3);
        await Assert.That(running.Run.Diagnostics).IsEqualTo("");
        var said = running.Run.At("Said").OfType<IHasDynamicMembers>().ToList();
        await Assert.That(Member(said[0], "Size")?.ToString()).IsEqualTo("1");
        await Assert.That(Member(said[0], "IsFolder")?.ToString()).IsEqualTo("False");
        await Assert.That(Member(said[1], "IsFolder")?.ToString()).IsEqualTo("True");
        await Assert.That(Member(said[2], "Nothing")?.ToString()).IsEqualTo("True");
        await Wait.Until(() => Errors(running.Run).Contains("is a folder", StringComparison.Ordinal)); // only the folder is refused
        await Assert.That(running.Run.At("Sink").Count + running.Run.Unhandled.Count).IsEqualTo(1);

        static object? Member(IHasDynamicMembers message, string name) => message.TryGetMember(name, out var value) ? value : null;
    }
}

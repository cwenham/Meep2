using System.Runtime.Versioning;
using Meep2.Cli;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;
using static Meep2.SDK.Messages.Sensitivity;

namespace Meep2.Tests;

/// <summary>
/// Where messages may leave the pipeline by how sensitive they are (sensitivity.md, Q848 to Q852, Q859): what's usual,
/// <c>@clear</c>, what Learn and Classify let out, and what the loader says before anything runs.
/// </summary>
public class ClearanceTests
{
    private const string Secret = "swordfish";

    // A line below a secret the loader can only say might be at a level, so the pipeline loads whatever becomes of it. What
    // the line makes is at Out, and its errors at Errors.
    private static string Marked(string level, string line, string defaults = "") => $"""
        {defaults}
        Prose "{Secret}"
            Mark {level} where msg.Text != ""
                {line}
                    Sink as Out @no-errors
                    Sink as Errors @errors
        """;

    // The same, with a secret that's always at the level.
    private static string Always(string level, string line) => $"""
        Prose "{Secret}" {(level == "unmarked" ? "" : "@sensitivity=" + level)}
            {line}
        """;

    // What anyone but you may do with a file or a folder.
    [UnsupportedOSPlatform("windows")]
    private static UnixFileMode Others(string path) =>
        File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    [Test]
    public async Task What_may_leave_goes_by_the_table_unless_a_line_says()
    {
        var elsewhere = Exit.To("example.com", encrypted: true, writtenInFull: true);
        var open = Exit.To("example.com", encrypted: false, writtenInFull: true);
        var here = Exit.To("localhost", encrypted: false, writtenInFull: true);
        var disk = Exit.Disk("notes.txt", writtenInFull: true);

        ExitBarrier Usual(Sensitivity level, Exit exit, OutputPlace output = OutputPlace.Log) => Clearance.Usual.To(level, exit, output);

        foreach (var exit in new[] { Exit.Output, disk, elsewhere, open, here, Exit.Learned })
        {
            await Assert.That(Usual(Benign, exit)).IsEqualTo(ExitBarrier.None);
            await Assert.That(Usual(Unmarked, exit)).IsEqualTo(ExitBarrier.None);
            await Assert.That(Usual(Delicate, exit)).IsEqualTo(ExitBarrier.None);
            await Assert.That(Usual(Grave, exit)).IsEqualTo(ExitBarrier.Grave);
            await Assert.That(Clearance.UpTo(Classified).To(Grave, exit, OutputPlace.Terminal)).IsEqualTo(ExitBarrier.Grave);
            // Below what's usual, as well as above it.
            await Assert.That(Clearance.UpTo(Benign).To(Unmarked, exit, OutputPlace.Terminal)).IsEqualTo(ExitBarrier.NotCleared);
        }
        await Assert.That(Usual(Compromising, Exit.Output)).IsEqualTo(ExitBarrier.NotCleared);
        await Assert.That(Usual(Classified, Exit.Output, OutputPlace.Terminal)).IsEqualTo(ExitBarrier.None);
        await Assert.That(Usual(Compromising, disk)).IsEqualTo(ExitBarrier.None);
        await Assert.That(Usual(Classified, disk)).IsEqualTo(ExitBarrier.NotCleared);
        await Assert.That(Usual(Compromising, here)).IsEqualTo(ExitBarrier.None);
        await Assert.That(Usual(Compromising, Exit.Learned)).IsEqualTo(ExitBarrier.NotCleared);
        await Assert.That(Usual(Compromising, elsewhere)).IsEqualTo(ExitBarrier.NotCleared);
        await Assert.That(Clearance.UpTo(Compromising).To(Compromising, elsewhere, OutputPlace.Log)).IsEqualTo(ExitBarrier.None);
        await Assert.That(Clearance.UpTo(Classified).To(Classified, elsewhere, OutputPlace.Log)).IsEqualTo(ExitBarrier.NeedsPermission);
        // Nothing a line says sends it unencrypted.
        await Assert.That(Clearance.UpTo(Classified).To(Compromising, open, OutputPlace.Log)).IsEqualTo(ExitBarrier.NotEncrypted);
        await Assert.That(() => Clearance.UpTo(Grave)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments("https://example.com/in", ExitKind.Network, true)]
    [Arguments("http://example.com/in", ExitKind.Network, false)]
    [Arguments("wss://example.com/in", ExitKind.Network, true)]
    [Arguments("tcp://example.com:9", ExitKind.Network, false)]
    [Arguments("http://localhost:8080/", ExitKind.ThisMachine, false)]
    [Arguments("http://notes.localhost/", ExitKind.ThisMachine, false)]
    [Arguments("http://127.8.0.1/", ExitKind.ThisMachine, false)]
    [Arguments("http://[::1]:8080/", ExitKind.ThisMachine, false)]
    [Arguments("http://localhost.example.com/", ExitKind.Network, false)]
    [Arguments("http://192.168.0.2/", ExitKind.Network, false)]
    public async Task An_address_is_another_machine_unless_its_loopback(string address, ExitKind kind, bool encrypted)
    {
        var exit = Exit.To(new Uri(address));

        await Assert.That(exit.Kind).IsEqualTo(kind);
        await Assert.That(exit.Encrypted).IsEqualTo(encrypted);
    }

    [Test]
    [Arguments("delicate", "", true)]
    [Arguments("compromising", "", false)]
    [Arguments("compromising", "@clear=compromising", true)]
    [Arguments("classified", "@clear=compromising", false)]
    [Arguments("classified", "@clear=classified", true)]
    [Arguments("delicate", "@clear=unmarked", false)]
    [Arguments("grave", "@clear=classified", false)]
    public async Task WriteLine_writes_only_what_its_cleared_for_where_a_log_would_have_it(string level, string clear, bool written)
    {
        var run = await TestRun.Start(Marked(level, $$"""WriteLine "it's {msg.Text}" {{clear}}"""));

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(run.Output.ToString().Contains(Secret, StringComparison.Ordinal)).IsEqualTo(written);
        await Assert.That(run.At("Errors").Count).IsEqualTo(written ? 0 : 1);
        if (!written)
        {
            var refused = (NotCleared)run.At("Errors").Single();
            await Assert.That(refused.Gate.Verb).IsEqualTo("WriteLine");
            await Assert.That(refused.Sensitivity.ToString()).IsEqualTo(level, StringComparison.OrdinalIgnoreCase);
            await Assert.That(refused.Error).DoesNotContain(Secret);
        }
        // The message itself goes on to the lines below, which are asked for themselves, as it does past any WriteLine.
        await Assert.That(run.At("Out").Count).IsEqualTo(1);
    }

    [Test]
    public async Task What_a_line_says_that_isnt_from_the_message_needs_no_clearing()
    {
        await using var server = new TestServer(context => TestServer.Reply(context, 200, "{}"));
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" @sensitivity=classified
                WriteLine "one came"
                Fetch "{{server.Url}}/feed"
                    Sink as Fetched
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.Output.ToString()).Contains("one came");
        await Assert.That(run.At("Fetched").Single()).IsNotAssignableTo<ErrorMessage>();
    }

    [Test]
    [Arguments("compromising", "", true)]
    [Arguments("classified", "", false)]
    [Arguments("classified", "@clear=classified", true)]
    [Arguments("compromising", "@clear=delicate", false)]
    [Arguments("grave", "@clear=classified", false)]
    public async Task Save_writes_only_what_its_cleared_for(string level, string clear, bool saved)
    {
        using var folder = new TemporaryFolder();
        var run = await TestRun.Start(Marked(level, $$"""Save "{{folder.Path}}/new/notes.txt" {{clear}}"""));

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(File.Exists(Path.Combine(folder.Path, "new/notes.txt"))).IsEqualTo(saved);
        await Assert.That(run.At("Errors").OfType<NotCleared>().Count()).IsEqualTo(saved ? 0 : 1);
        // Not even the folder is made for what's refused.
        await Assert.That(Directory.Exists(Path.Combine(folder.Path, "new"))).IsEqualTo(saved);
    }

    [Test]
    public async Task Files_made_for_compromising_messages_are_readable_only_by_you()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TemporaryFolder();
        // One anyone can get to, unlike a folder made for a test, which nobody else can look in whatever its files say.
        var shared = Directory.CreateDirectory($"/tmp/meep-test-{Guid.NewGuid():N}",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute).FullName;
        var open = Path.Combine(shared, "open.txt");
        await File.WriteAllTextAsync(open, "before\n");
        File.SetUnixFileMode(open, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        using var _ = new Deleted(shared);
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" times=2 @sensitivity=compromising
                Save "{{folder.Path}}/made/private.txt"
                Save "{{open}}"
                Record "{{folder.Path}}/private.meeprec"
            """);

        await Assert.That(run.Unhandled).IsEmpty().Because(string.Join("\n", run.Unhandled.Select(e => e.Error)));
        await Assert.That(Others(Path.Combine(folder.Path, "made/private.txt"))).IsEqualTo(UnixFileMode.None);
        await Assert.That(Others(Path.Combine(folder.Path, "made"))).IsEqualTo(UnixFileMode.None);
        await Assert.That(Others(Directory.EnumerateFiles(folder.Path, "private*.meeprec").Single())).IsEqualTo(UnixFileMode.None);
        // A file that was there keeps its permissions, and the pipeline says so, once.
        await Assert.That(Others(open)).IsEqualTo(UnixFileMode.OtherRead);
        await Assert.That(run.Notices.Count(n => n.Contains("open.txt", StringComparison.Ordinal))).IsEqualTo(1).Because(string.Join("\n", run.Notices));
    }

    [Test]
    public async Task A_database_is_judged_by_what_would_be_stored_in_it()
    {
        using var folder = new TemporaryFolder();
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}"
                Mark classified where msg.Text != ""
                    Insert into Kept file="{{folder.Path}}/a.db" text=msg.Text
                        Sink as Errors @errors
                    Insert into Counted file="{{folder.Path}}/b.db" text="one"
                        Sink as CountedErrors @errors
                    Insert into Cleared file="{{folder.Path}}/c.db" text=msg.Text @clear=classified
                        Sink as ClearedErrors @errors
            """);

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(run.At("Errors").Single()).IsTypeOf<NotCleared>();
        await Assert.That(run.At("ClearedErrors")).IsEmpty();
        await Assert.That(run.At("CountedErrors").OfType<NotCleared>()).IsEmpty();
        if (!OperatingSystem.IsWindows())
            await Assert.That(Others(Path.Combine(folder.Path, "c.db"))).IsEqualTo(UnixFileMode.None);
    }

    [Test]
    public async Task Another_program_on_this_machine_may_have_whats_compromising()
    {
        var asked = 0;
        await using var server = new TestServer(context =>
        {
            Interlocked.Increment(ref asked);
            return TestServer.Reply(context, 200, "{}");
        });

        var allowed = await TestRun.Start(Marked("compromising", $$"""Fetch "{{server.Url}}/?q={msg.Text}" """));
        var refused = await TestRun.Start(Marked("classified", $$"""Fetch "{{server.Url}}/?q={msg.Text}" """));
        var sent = await TestRun.Start(Marked("classified", $"""Send "{server.Url}/" """));

        await Assert.That(allowed.At("Errors")).IsEmpty();
        await Assert.That(refused.At("Errors").Single()).IsTypeOf<NotCleared>();
        await Assert.That(sent.At("Errors").Single()).IsTypeOf<NotCleared>();
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    [Arguments("", "http://meep.invalid/", "since the connection isn't encrypted")]
    [Arguments("#holds meep.network.send", "https://meep.invalid/", "meep.sensitivity.send for classified")]
    public async Task Whats_classified_leaves_the_machine_only_encrypted_and_with_the_permission(string holds, string address, string expected)
    {
        var run = await TestRun.Start(Marked("classified", $"""Send "{address}" @clear=classified""", holds));

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(run.At("Errors").Single()).IsTypeOf<NotCleared>();
        await Assert.That(((ErrorMessage)run.At("Errors").Single()).Error).Contains(expected);
    }

    [Test]
    public async Task A_script_that_may_fetch_needs_clearing_for_what_it_reads()
    {
        var refused = await TestRun.Start(Script("compromising", """holds="meep.network.send" """));
        var cleared = await TestRun.Start(Script("compromising", """holds="meep.network.send" @clear=compromising"""));
        var local = await TestRun.Start(Script("compromising", """holds="meep.network.send:127.0.0.1:9" """));
        var quiet = await TestRun.Start(Script("grave", ""));

        await Assert.That(refused.At("Errors").Single()).IsTypeOf<NotCleared>();
        await Assert.That(refused.At("Out")).IsEmpty();
        await Assert.That(cleared.At("Out").Count).IsEqualTo(1);
        await Assert.That(local.At("Out").Count).IsEqualTo(1);
        // One that can't send anything anywhere may read even what's grave.
        await Assert.That(quiet.At("Out").Single().Sensitivity).IsEqualTo(Grave);

        static string Script(string level, string options) => $$"""
            Prose "{{Secret}}"
                Mark {{level}} where msg.Text != ""
                    Run {{options}}
                        script = lua:
                            return "ran"
                        Sink as Out @no-errors
                        Sink as Errors @errors
            """;
    }

    [Test]
    public async Task Errors_that_may_not_leave_by_a_module_pass_it_by()
    {
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" times=3 @sensitivity=compromising
                Boom
                    WriteLine @errors
                        Sink as Below @errors
            """);

        await Assert.That(run.Output.ToString()).DoesNotContain(Secret);
        // They stay what they were, rather than becoming errors about errors, and it's said once.
        await Assert.That(run.At("Below").Count).IsEqualTo(3);
        await Assert.That(run.At("Below").OfType<NotCleared>()).IsEmpty();
        await Assert.That(run.Notices.Count(n => n.Contains("pass WriteLine", StringComparison.Ordinal))).IsEqualTo(1).Because(string.Join("\n", run.Notices));
    }

    [Test]
    [Arguments("delicate", "", true)]
    [Arguments("compromising", "", false)]
    [Arguments("compromising", "@clear=compromising", true)]
    [Arguments("grave", "@clear=classified", false)]
    public async Task A_tree_learns_only_what_its_line_is_cleared_for(string level, string clear, bool learned)
    {
        using var folder = new TemporaryFolder();
        var file = Path.Combine(folder.Path, "tree.json");
        var run = await TestRun.Start(Marked(level, $"""Learn "words" class="x" file="{file}" {clear}"""));

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(File.Exists(file) && File.ReadAllText(file).Contains(Secret, StringComparison.Ordinal)).IsEqualTo(learned);
        await Assert.That(run.At("Errors").OfType<NotCleared>().Count()).IsEqualTo(learned ? 0 : 1);
    }

    [Test]
    public async Task A_verdict_is_as_sensitive_as_what_its_classes_were_named_from()
    {
        using var folder = new TemporaryFolder();

        async Task<ClassifiedMessage> Verdict(string tree, string learn)
        {
            var file = Path.Combine(folder.Path, tree + ".json");
            var taught = await TestRun.Start($"""
                Prose "{Secret}" @sensitivity=compromising
                    Learn "{tree}" {learn} file="{file}" @clear=compromising
                """);
            await Assert.That(taught.Unhandled).IsEmpty().Because(taught.Diagnostics);
            // The level's kept in the file, so it's known in another run too.
            var asked = await TestRun.Start($"""
                Prose "{Secret}"
                    Classify "{tree}" min-training=1 file="{file}"
                        Sink
                """);
            return (ClassifiedMessage)asked.At("Sink").Single();
        }

        // The words were private too, but only a class's name can be given away by a verdict.
        await Assert.That((await Verdict("written", "class=\"x\"")).Sensitivity).IsEqualTo(Unmarked);
        await Assert.That((await Verdict("worked-out", "class=msg.Text")).Sensitivity).IsEqualTo(Compromising);
    }

    [Test]
    public async Task What_the_core_verbs_say_went_wrong_leaves_out_what_the_message_chose()
    {
        using var folder = new TemporaryFolder();
        var blocker = folder.Write("blocker", "a file, so nothing can be saved under it");
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" @sensitivity=compromising
                Save "{{blocker}}/{msg.Text}.txt"
                Fetch "http://127.0.0.1:9/{msg.Text}"
                Send "http://127.0.0.1:9/{msg.Text}"
            """);

        await Assert.That(run.Unhandled.Count).IsEqualTo(3).Because(run.Diagnostics);
        foreach (var error in run.Unhandled)
        {
            await Assert.That(error.Error).Contains(Secret);
            await Assert.That(error.SafeText).IsNotEmpty();
            await Assert.That(error.SafeText).DoesNotContain(Secret);
        }
    }

    [Test]
    public async Task A_plugin_that_doesnt_say_where_messages_go_is_taken_at_its_worst()
    {
        await Assert.That(Exit.Undeclared(typeof(Sender))).IsEqualTo(Exit.Somewhere(encrypted: false) with { MayDiffer = false });
        await Assert.That(Exit.Undeclared(typeof(Outlet))).IsEqualTo(Exit.Anywhere);
        await Assert.That(Exit.Undeclared(typeof(Support.Tally))).IsEqualTo(Exit.None);
        await Assert.That(Exit.Undeclared(typeof(Save))).IsEqualTo(Exit.None);

        var taken = new List<Message>();
        var errors = new Collect<Message>();
        var builder = new PipelineBuilder(options: new PipelineOptions { Credential = PipelineCredential.Owner("a test built it") });
        var source = builder.AddSource(() => new Support.Numbers(1), options: new NodeOptions { Sensitivity = Compromising });
        var outlet = builder.Add(() => new Outlet(taken.Add));
        var cleared = builder.Add(() => new Outlet(taken.Add), options: new NodeOptions { Clear = Clearance.UpTo(Compromising) });
        builder.Connect(source, outlet);
        builder.Connect(source, cleared);
        builder.Connect(outlet, builder.Add(() => errors));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        await Assert.That(taken.Count).IsEqualTo(1);
        await Assert.That(errors.Received.Single()).IsTypeOf<NotCleared>();
    }

    [Test]
    [Arguments("classified", 1)]
    [Arguments("grave", 0)]
    public async Task What_holds_a_grave_message_isnt_saved(string level, int batches)
    {
        using var folder = new TemporaryFolder();
        var state = new StateSettings { Folder = Path.Combine(folder.Path, "state"), Sync = false, Flush = TimeSpan.FromDays(1), ClockSynchronised = () => true };
        // The second run finishes a batch only if the first one's message was kept for it.
        var text = $"""
            Interval 1h payload="{Secret}" @sensitivity={level}
                Sink as Ticks
                Batch 2
                    Sink
            """;
        var time = new FakeTime();
        IReadOnlyList<string> notices;
        await using (var first = TestRun.Begin(text, time: time, state: state))
        {
            await Wait.Until(() => first.Run.At("Ticks").Count == 1);
            await first.Quiet();
            await first.DisposeAsync();
            notices = [.. first.Run.Notices];
        }
        time.Advance(TimeSpan.FromHours(1));
        await using var second = TestRun.Begin(text, time: time, state: state);
        await Wait.Until(() => second.Run.At("Ticks").Count == 1);
        await second.Quiet();

        await Assert.That(second.Run.At("Sink").Count).IsEqualTo(batches);
        await Assert.That(notices.Count(n => n.Contains("Batch", StringComparison.Ordinal) && n.Contains("grave", StringComparison.Ordinal))).IsEqualTo(1 - batches).Because(string.Join("\n", notices));
    }

    [Test]
    public async Task A_machine_isnt_moved_by_a_grave_message()
    {
        static string Machine(string level) => $$"""
            machine Light
                start dark
                dark
                    on "press" -> lit
                lit

            Say "press"
                Mark {{level}} where msg.Text != ""
                    Change Light name=msg.Device
                        Sink as Out @no-errors
                        Sink as Errors @errors
            """;

        var moved = await TestRun.Start(Machine("classified"), machines: new MemoryMachines());
        var refused = await TestRun.Start(Machine("grave"), machines: new MemoryMachines());

        await Assert.That(moved.At("Errors")).IsEmpty().Because(moved.Diagnostics);
        await Assert.That(moved.At("Out")).IsNotEmpty();
        await Assert.That(refused.At("Errors").Single()).IsTypeOf<NotCleared>().Because(refused.Diagnostics);
        await Assert.That(refused.At("Out")).IsEmpty();
    }

    [Test]
    [Arguments("compromising", "WriteLine", "What reaches WriteLine is compromising, from Prose on line 1, and WriteLine isn't cleared for it. Take the details out above it and say so there with @lower, or write @clear=compromising if the pipeline's log may have them.")]
    [Arguments("compromising", "Send \"https://example.com/in\"", "or write @clear=compromising if example.com may have them.")]
    [Arguments("compromising", "Send \"http://example.com/in\" @clear=compromising", "the connection to example.com isn't encrypted")]
    [Arguments("compromising", "Fetch \"https://example.com/?who={msg.Text}\"", "if example.com may have them")]
    [Arguments("compromising", "Learn \"t\" class=\"x\"", "if the tree may have them")]
    [Arguments("classified", "Save \"notes.txt\"", "if notes.txt may have them")]
    [Arguments("unmarked", "Save \"notes.txt\" @clear=benign", "Save's line lets out nothing above benign, as it says @clear=benign")]
    [Arguments("grave", "Save \"notes.txt\" @clear=classified", "nothing lets a grave message out of the pipeline. Keep it from reaching Save.")]
    public async Task What_would_always_be_refused_is_an_error_as_it_loads(string level, string line, string expected)
    {
        var run = await TestRun.Start(Always(level, line), run: false);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics).Contains(expected);
        await Assert.That(run.Result.Diagnostics.Count).IsEqualTo(1);

        // What only might be that sensitive is a warning.
        if (level is not "unmarked")
        {
            var maybe = await TestRun.Start(Marked(level, line), run: false);
            await Assert.That(maybe.Result.Pipeline).IsNotNull();
            await Assert.That(maybe.Diagnostics).Contains("warning").And.Contains($"can be {level}, from Mark on line 3").And.Contains("Such messages are refused as they come.");
        }
    }

    [Test]
    [Arguments("compromising", "Send \"https://example.com/in\" @clear=compromising")]
    [Arguments("compromising", "Fetch \"https://example.com/feed\"")]
    [Arguments("compromising", "Save \"notes.txt\"")]
    [Arguments("compromising", "WriteLine \"one came\"")]
    [Arguments("compromising", "WriteLine @clear=compromising")]
    [Arguments("compromising", "Fetch \"http://localhost:9/{msg.Text}\"")]
    [Arguments("compromising", "Render meep'clean' @lower=benign\n        Send \"https://example.com/in\"")]
    [Arguments("compromising", "Where msg.Sensitivity < compromising\n        Send \"https://example.com/in\"")]
    [Arguments("compromising", "Where msg.Text != \"\" and not (msg.Sensitivity >= compromising)\n        WriteLine")]
    [Arguments("grave", "Where msg.Text != \"\"")]
    [Arguments("delicate", "Send \"https://example.com/in\" @clear=delicate")]
    [Arguments("unmarked", "Send \"https://example.com/in\"")]
    public async Task What_may_leave_loads_without_a_word(string level, string line)
    {
        var run = await TestRun.Start(Always(level, line), run: false);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.Result.Pipeline).IsNotNull();
    }

    [Test]
    [Arguments("Where msg.Sensitivity <= compromising")]
    [Arguments("Where msg.Sensitivity == compromising or msg.Text == \"\"")]
    [Arguments("Where not (msg.Sensitivity < compromising)")]
    [Arguments("Where msg.Text != \"\"")]
    public async Task What_a_filter_lets_through_is_still_as_sensitive(string filter)
    {
        var run = await TestRun.Start(Always("compromising", $"{filter}\n        WriteLine"), run: false);

        await Assert.That(run.Diagnostics).Contains("What reaches WriteLine is compromising, from Prose on line 1");
    }

    [Test]
    public async Task Whats_delicate_and_leaves_the_machine_is_worth_a_warning()
    {
        var run = await TestRun.Start(Always("delicate", "Send \"https://example.com/in\""), run: false);

        await Assert.That(run.Result.Pipeline).IsNotNull();
        await Assert.That(run.Diagnostics).Contains("leaves this machine for example.com. If that's all right, say so with @clear=delicate.");
    }

    [Test]
    [Arguments(OutputPlace.Terminal, "compromising", true, false)]
    [Arguments(OutputPlace.Terminal, "classified", true, false)]
    [Arguments(OutputPlace.Terminal, "grave", false, true)]
    [Arguments(OutputPlace.Log, "compromising", false, true)]
    [Arguments(OutputPlace.Undecided, "compromising", true, true)]
    public async Task Your_own_terminal_may_have_more_than_a_log(OutputPlace output, string level, bool loads, bool says)
    {
        var options = new PipelineOptions { Output = output, Credential = PipelineCredential.Owner("a test built it") };
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).AddAssembly(RuntimeModules.Assembly);
        var (modules, diagnostics) = new PipelineLoader(registry).Define(Script.Parse($"Interval 1s @sensitivity={level}\n    WriteLine"), options);

        await Assert.That(modules is not null).IsEqualTo(loads).Because(string.Join("\n", diagnostics));
        await Assert.That(diagnostics.Any()).IsEqualTo(says);
    }

    [Test]
    [Arguments("", true)]
    [Arguments("X-Forwarded-For: 203.0.113.9", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https", false)]
    [Arguments("X-Forwarded-Proto: https", false)]
    [Arguments("Via: 1.1 proxy", false)]
    public async Task A_reply_goes_where_the_request_came_from(string headers, bool answered)
    {
        var port = TestServer.FreePort();
        await using var running = TestRun.Begin($$"""
            Listen "http://127.0.0.1:{{port}}/in/" @sensitivity=compromising
                Send text="got {msg.Text}"
                    Sink as Errors @errors
            """);
        // A Listen is under way before its port is open.
        await Wait.Until(() =>
        {
            using var probe = new System.Net.Sockets.TcpClient();
            try
            {
                probe.Connect(System.Net.IPAddress.Loopback, port);
                return true;
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
        });
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/in/") { Content = new StringContent(Secret) };
        foreach (var header in headers.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            request.Headers.Add(header.Split(": ")[0], header.Split(": ")[1]);

        using var response = await Wait.For(client.SendAsync(request));

        await Assert.That((await response.Content.ReadAsStringAsync()).Contains(Secret, StringComparison.Ordinal)).IsEqualTo(answered);
        if (!answered)
            await Assert.That(running.Run.At("Errors").OfType<NotCleared>().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments("WriteLine @clear=grave", "Nothing lets a grave message out of the pipeline. The most that @clear can let out is classified.")]
    [Arguments("WriteLine @clear", "@clear needs the level of the most sensitive message that may leave here")]
    [Arguments("WriteLine @clear=secret", "secret")]
    [Arguments("Where msg.Text != \"\" @clear=compromising", "nothing of one leaves by this Where")]
    public async Task A_clearance_that_makes_no_sense_is_an_error_as_it_loads(string line, string expected)
    {
        var run = await TestRun.Start(Always("unmarked", line), run: false);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task State_that_wont_be_saved_is_worth_a_warning()
    {
        using var folder = new TemporaryFolder();
        var state = new StateSettings { Folder = folder.Path, Sync = false };

        var lost = await TestRun.Start(Always("grave", "Batch 5"), run: false, state: state);
        var meant = await TestRun.Start(Always("grave", "Batch 5 @state=none"), run: false, state: state);
        var kept = await TestRun.Start(Always("classified", "Batch 5"), run: false, state: state);

        await Assert.That(lost.Diagnostics).Contains("Batch keeps its state only in memory, since what reaches it is grave, from Prose on line 1");
        await Assert.That(meant.Diagnostics).IsEmpty();
        await Assert.That(kept.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task The_editor_and_check_say_how_sensitive_messages_are_at_each_module()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("p.meep", """
            Interval 1s @sensitivity=classified
                WriteLine "{msg.Count}"
                Render meep'clean' @lower=benign
                    WriteLine
            """);

        async Task<string> Check(params string[] arguments)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            await Wait.For(MeepCommand.RunAsync(["check", .. arguments], output, error, CancellationToken.None));
            return $"{output}{error}";
        }

        var verbose = await Check("--verbose", file);
        // Nothing says what will run it, so what a terminal could have is only a warning.
        await Assert.That(verbose).Contains("warning: What reaches WriteLine is classified").And.Contains("Under meep run, your own terminal may have them all the same.");
        await Assert.That(verbose).Contains("Sensitivity: up to classified, from Interval on line 1.");
        await Assert.That(verbose).Contains("Sensitivity: it takes messages up to classified, from Interval on line 1, and what goes on from it is up to benign.");
        await Assert.That(await Check(file)).DoesNotContain("Sensitivity:");
        await Assert.That(await Check("--verbose")).Contains("meep check takes one or more pipeline files");
    }

    // Deletes a folder outside the ones made for tests, however the test ends.
    private sealed class Deleted(string folder) : IDisposable
    {
        public void Dispose() => Directory.Delete(folder, recursive: true);
    }

    /// <summary>A plugin's sender that says only that it asks to use the network.</summary>
    [ChecksPermission(MeepPermissions.NetworkSend, "where it sends")]
    private sealed class Sender : AInflection<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    /// <summary>A plugin's outlet that says nothing of where messages go.</summary>
    [Role(VerbRole.Outlet)]
    private sealed class Outlet(Action<Message> take) : AInflection<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            take(message);
            return ValueTask.CompletedTask;
        }
    }
}

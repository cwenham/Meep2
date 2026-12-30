using System.Runtime.Versioning;
using Meep2.Cli;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Security;
using Meep2.Tests.Support;
using static Meep2.SDK.Messages.Sensitivity;

namespace Meep2.Tests;

/// <summary>
/// How sensitive databases and files are marked as, for every pipeline (sensitivity.md, Q841, Q855, Q937): the list, what
/// reading and writing them does, what the loader says, and <c>meep mark</c>.
/// </summary>
public sealed class MarksTests
{
    // ---- What a mark is on ----

    [Test]
    public async Task A_mark_is_on_the_file_however_its_written()
    {
        using var folder = new TemporaryFolder();
        var databases = Directory.CreateDirectory(Path.Combine(folder.Path, "databases")).FullName;
        var file = Path.Combine(databases, "shop.sqlite");
        await File.WriteAllTextAsync(file, "");
        var marks = new Marks([PlaceMark.Database("shop", Compromising, folder.Path, folder.Path), PlaceMark.Files("notes", Classified, folder.Path), PlaceMark.Files("notes/*.md", Delicate, folder.Path)]);

        await Assert.That(marks.Of(file)).IsEqualTo(Compromising);
        // SQLite keeps rows in files beside it.
        await Assert.That(marks.Of(file + "-wal")).IsEqualTo(Compromising);
        await Assert.That(marks.Of(Path.Combine(databases, "../databases/shop.sqlite"))).IsEqualTo(Compromising);
        await Assert.That(marks.Of(Path.Combine(databases, "other.sqlite"))).IsEqualTo(Unmarked);
        // A folder's mark is on everything in it, and the highest mark counts.
        await Assert.That(marks.Of(Path.Combine(folder.Path, "notes/deep/er.txt"))).IsEqualTo(Classified);
        await Assert.That(marks.Of(Path.Combine(folder.Path, "notes/a.md"))).IsEqualTo(Classified);
        await Assert.That(marks.Of(Path.Combine(folder.Path, "notes2/a.md"))).IsEqualTo(Unmarked);
        if (OperatingSystem.IsMacOS())
            await Assert.That(marks.Of(Path.Combine(databases, "SHOP.sqlite"))).IsEqualTo(Compromising);
        if (OperatingSystem.IsWindows())
            return;
        var link = Path.Combine(folder.Path, "innocent.db");
        File.CreateSymbolicLink(link, file);
        await Assert.That(marks.Of(link)).IsEqualTo(Compromising);
    }

    [Test]
    [Arguments("notes/a.md", Classified, Classified)]
    [Arguments("notes/*.md", Classified, Classified)]
    [Arguments("*/a.md", Unmarked, Classified)]
    [Arguments("**", Unmarked, Classified)]
    [Arguments("other/*.md", Unmarked, Unmarked)]
    public async Task What_a_pattern_may_find_is_marked_at_least_and_at_most(string pattern, Sensitivity least, Sensitivity most)
    {
        using var folder = new TemporaryFolder();
        var marks = new Marks([PlaceMark.Files("notes/**", Classified, folder.Path)]);

        await Assert.That(marks.Among(Path.Combine(folder.Path, pattern))).IsEqualTo(new MarkedRange(least, most));
    }

    [Test]
    public async Task A_mark_has_to_say_something()
    {
        await Assert.That(() => PlaceMark.Database("shop", Unmarked, "/m", "/")).Throws<FormatException>().WithMessageContaining("meep mark remove");
        await Assert.That(() => PlaceMark.Database("sh*p", Classified, "/m", "/")).Throws<FormatException>().WithMessageContaining("Give a path, with a / in it");
        await Assert.That(() => PlaceMark.Files(" ", Classified, "/")).Throws<FormatException>();
    }

    // ---- The list ----

    [Test]
    public async Task The_list_keeps_marks_for_the_person_running_Meep_alone()
    {
        using var folder = new TemporaryFolder();
        var list = new MarkList(folder.Path);
        await Assert.That(list.Load().All).IsEmpty();

        list.Change(marks => marks.And(new Marks([PlaceMark.Database("the shop", Compromising, folder.Path, folder.Path), PlaceMark.Files("/srv/My Files/**", Grave, folder.Path)])));

        await Assert.That(list.Load().All.Select(m => m.ToString())).IsEquivalentTo(["database the shop compromising", "files /srv/My Files/** grave"]);
        if (!OperatingSystem.IsWindows())
            await Assert.That(File.GetUnixFileMode(list.Path)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    [Arguments("database shop", "Line 3 of")]
    [Arguments("database shop secret", "secret isn't a level")]
    [Arguments("table shop classified", "it starts with table")]
    [Arguments("database shop unmarked", "meep mark remove")]
    public async Task A_line_that_isnt_a_mark_is_named(string line, string says)
    {
        using var folder = new TemporaryFolder();
        folder.Write("marks", $"# a comment\n\n{line}\n");

        await Assert.That(() => new MarkList(folder.Path).Load()).Throws<MarkListException>().WithMessageContaining(says);
    }

    [Test]
    public async Task Changes_made_at_once_all_count()
    {
        using var folder = new TemporaryFolder();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            new MarkList(folder.Path).Change(marks => marks.And(new Marks([PlaceMark.Database($"d{i}", Delicate, folder.Path, folder.Path)]))))));

        await Assert.That(new MarkList(folder.Path).Load().All.Count).IsEqualTo(12);
    }

    // ---- What's read ----

    // A database called shop with two orders in it, in a Meep folder of its own.
    private static async Task<TemporaryFolder> Shop()
    {
        var meep = new TemporaryFolder();
        var made = await TestRun.Start("""
            Orders "1:Ann:12.50, 2:Bob:3"
                Insert database="shop"
            """, meepFolder: meep.Path);
        await Assert.That(made.Unhandled).IsEmpty();
        return meep;
    }

    private static MarksSource Marked(TemporaryFolder meep, params string[] lines) => MarksSource.Of(new MarkList(meep.Path).Read(string.Join('\n', lines)));

    [Test]
    [Arguments("", "", Unmarked)]
    [Arguments("compromising", "", Compromising)]
    [Arguments("compromising", "@sensitivity=benign", Compromising)]
    [Arguments("compromising", "@sensitivity=classified", Classified)]
    [Arguments("classified", "@lower=benign", Benign)]
    public async Task What_Query_reads_is_as_sensitive_as_its_database_is_marked(string mark, string modifier, Sensitivity expected)
    {
        using var meep = await Shop();
        var marks = mark.Length == 0 ? MarksSource.None : Marked(meep, $"database shop {mark}");
        var run = await TestRun.Start($"""
            Interval 1ms count=1
                Query "SELECT count(*) AS N, sum(Total) AS T FROM Orders" database="shop" {modifier}
                    Sink as Sums
                Query "SELECT 1 AS N" database="elsewhere"
                    Sink as Elsewhere
                Query "SELECT Name FROM Missing" database="shop" {modifier}
                    Sink as Errors @errors
            """, meepFolder: meep.Path, marks: marks);

        await Assert.That(run.At("Sums").Single().Sensitivity).IsEqualTo(expected);
        await Assert.That(run.At("Elsewhere").All(m => m.Sensitivity == Unmarked)).IsTrue();
        // An error can quote what the module read, so @lower says nothing of it.
        if (modifier != "@lower=benign")
            await Assert.That(run.At("Errors").Single().Sensitivity).IsEqualTo(expected);
    }

    [Test]
    public async Task What_comes_from_marked_files_is_as_sensitive_as_they_are()
    {
        using var folder = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "private"));
        folder.Write("private/a.txt", "a secret\n");
        folder.Write("b.txt", "nothing much\n");
        var marks = Marked(folder, $"files {folder.Path}/private classified");
        var run = await TestRun.Start($$"""
            Read "{{folder.Path}}/private/a.txt"
                Sink as ReadMarked
            Read "{{folder.Path}}/b.txt"
                Sink as ReadOpen
            Interval 1ms count=1
                Fetch "{{folder.Path}}/private/a.txt"
                    Sink as Fetched
                Fetch "{{folder.Path}}/private/{msg.Count}.txt"
                    Sink as Failed @errors
                Fetch "{{folder.Path}}/b.txt"
                    Sink as FetchedOpen
            """, marks: marks);

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(run.At("ReadMarked").First().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.At("ReadOpen").First().Sensitivity).IsEqualTo(Unmarked);
        await Assert.That(run.At("Fetched").Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.At("Failed").Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.At("FetchedOpen").Single().Sensitivity).IsEqualTo(Unmarked);
    }

    [Test]
    public async Task What_a_script_makes_of_a_file_is_as_sensitive_as_the_file()
    {
        using var folder = new TemporaryFolder();
        var (secret, open) = (folder.Write("secret.txt", "a secret"), folder.Write("open.txt", "nothing much"));
        var run = await TestRun.Start($"""
            Interval 1ms count=1
                Run lua'return #meep.read("{secret}")' holds="meep.files.read"
                    Sink as Secret
                Run lua'return #meep.read("{open}")' holds="meep.files.read"
                    Sink as Open
                Run lua'return 1'
                    Sink as Neither
            """, marks: Marked(folder, $"files {secret} classified"));

        await Assert.That(run.At("Secret").Single().Sensitivity).IsEqualTo(Classified).Because(run.Diagnostics);
        // Nobody has said what's in the other, so it isn't benign, as what only the tick went into is.
        await Assert.That(run.At("Open").Single().Sensitivity).IsEqualTo(Unmarked);
        await Assert.That(run.At("Neither").Single().Sensitivity).IsEqualTo(Benign);
    }

    [Test]
    public async Task Watch_marks_each_file_by_its_own_mark()
    {
        using var folder = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "private"));
        folder.Write("private/a.txt", "a");
        folder.Write("b.txt", "b");
        await using var running = TestRun.Begin($$"""
            Watch "{{folder.Path}}/**/*.txt" existing=true settle=10ms
                Sink
            """, marks: Marked(folder, $"files {folder.Path}/private classified"));
        await Wait.Until(() => running.Run.At("Sink").Count == 2);

        var events = running.Run.At("Sink").Cast<FileEvent>().ToDictionary(e => Path.GetFileName(e.Path), e => e.Sensitivity);
        await Assert.That(events["a.txt"]).IsEqualTo(Classified);
        await Assert.That(events["b.txt"]).IsEqualTo(Unmarked);
    }

    [Test]
    public async Task A_replayed_recording_is_at_least_as_sensitive_as_its_file()
    {
        using var folder = new TemporaryFolder();
        await TestRun.Start($"""
            Interval 1ms count=1 @sensitivity=delicate
                Record "{folder.Path}/r.meeprec"
            """);
        var recording = Directory.EnumerateFiles(folder.Path, "r*.meeprec").Single();
        var run = await TestRun.Start($"""
            Replay "{recording}"
                Sink
            """, marks: Marked(folder, $"files {folder.Path}/*.meeprec compromising"));

        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Compromising).Because(run.Diagnostics);
    }

    [Test]
    public async Task A_marked_tree_says_what_it_may_learn_and_how_sensitive_its_verdicts_are()
    {
        using var folder = new TemporaryFolder();
        var tree = Path.Combine(folder.Path, "words.tree");
        var marks = Marked(folder, $"files {tree} compromising");
        string Learning(string level) => $"""
            Prose "a swordfish" @sensitivity={level}
                Learn "words" class="fish" file="{tree}"
            """;

        var refused = await TestRun.Start(Learning("classified"), marks: marks);
        await Assert.That(refused.Diagnostics).Contains("error: What reaches Learn is classified").And.Contains("the tree is marked compromising");

        var taught = await TestRun.Start(Learning("compromising"), marks: marks);
        await Assert.That(taught.Diagnostics).IsEmpty();
        await Assert.That(taught.Unhandled).IsEmpty();
        var said = await TestRun.Start($"""
            Prose "a swordfish"
                Classify "words" file="{tree}"
                    Sink
            """, marks: marks);
        await Assert.That(said.At("Sink").Single().Sensitivity).IsEqualTo(Compromising).Because(said.Diagnostics);
    }

    [Test]
    public async Task What_a_module_takes_counts_for_what_it_makes_then_and_later()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("a.txt", "a");
        var made = new Collect<Message>();
        var builder = new PipelineBuilder(options: new PipelineOptions { Credential = PipelineCredential.Owner("a test built it"), Marks = Marked(folder, $"files {file} classified") });
        var source = builder.AddSource(() => new Numbers(1, 2));
        var reader = builder.Add(() => new Peeker(file));
        builder.Connect(source, reader);
        builder.Connect(reader, builder.Add(() => made));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        // The first is made from what it read, the second isn't, and nobody can tell for what it makes later.
        await Assert.That(made.Received.Select(m => m.Sensitivity)).IsEquivalentTo([Classified, Unmarked, Classified]).Because(string.Join("\n", made.Received));
    }

    // ---- What's written ----

    [Test]
    // The mark is the limit, in place of what's usual.
    [Arguments("", "compromising", "", true)]
    [Arguments("", "classified", "", false)]
    [Arguments("compromising", "compromising", "", true)]
    [Arguments("compromising", "classified", "", false)]
    [Arguments("classified", "classified", "", true)]
    [Arguments("delicate", "compromising", "", false)]
    // With @clear too, the lower counts.
    [Arguments("classified", "classified", "@clear=compromising", false)]
    [Arguments("compromising", "classified", "@clear=classified", false)]
    [Arguments("classified", "classified", "@clear=classified", true)]
    // Nothing takes what's grave.
    [Arguments("grave", "grave", "", false)]
    [Arguments("grave", "classified", "", true)]
    public async Task A_marked_place_takes_what_its_mark_says_and_no_more(string mark, string level, string clear, bool written)
    {
        using var meep = new TemporaryFolder();
        using var folder = new TemporaryFolder();
        var file = Path.Combine(folder.Path, "out.txt");
        var marks = mark.Length == 0 ? MarksSource.None : Marked(meep, $"database shop {mark}", $"files {file} {mark}");
        var run = await TestRun.Start($"""
            Prose "swordfish"
                Mark {level} where msg.Text != ""
                    Insert into Kept database="shop" text=msg.Text {clear}
                        Sink as InsertErrors @errors
                    Save "{file}" {clear}
                        Sink as SaveErrors @errors
            """, meepFolder: meep.Path, marks: marks);

        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        await Assert.That(run.At("InsertErrors").OfType<NotCleared>().Any()).IsEqualTo(!written);
        await Assert.That(run.At("SaveErrors").OfType<NotCleared>().Any()).IsEqualTo(!written);
        await Assert.That(File.Exists(DatabaseNames.FileOf(meep.Path, "shop"))).IsEqualTo(written);
        await Assert.That(File.Exists(file)).IsEqualTo(written);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task What_a_marked_place_makes_is_readable_only_by_you()
    {
        using var meep = new TemporaryFolder();
        var file = Path.Combine(meep.Path, "out.txt");
        var run = await TestRun.Start($"""
            Prose "nothing much"
                Insert into Kept file="{meep.Path}/a.db" text=msg.Text
                Save "{file}"
            """, marks: Marked(meep, $"files {meep.Path} compromising"));

        await Assert.That(run.Unhandled).IsEmpty();
        foreach (var made in new[] { file, Path.Combine(meep.Path, "a.db") })
            await Assert.That(File.GetUnixFileMode(made)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    [Arguments("benign", "", true)]
    [Arguments("unmarked", "", false)]
    [Arguments("delicate", "", false)]
    [Arguments("unmarked", "@clear=classified", false)]
    public async Task Only_whats_benign_goes_in_a_public_place(string level, string clear, bool written)
    {
        using var folder = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        // A public place is public whatever else is said of it.
        var marks = Marked(elsewhere, $"files {folder.Path}/docs benign", $"files {folder.Path}/docs/drafts classified");
        string Text(string path) => $"""
            Prose "docs"{(level == "unmarked" ? "" : $" @sensitivity={level}")}
                Save "{path}" {clear}
                    Sink as Errors @errors
            """;

        // Named by the message, so nobody knows until it comes.
        var chosen = await TestRun.Start(Text(folder.Path + "/{msg.Text}/drafts/a.txt"), marks: marks);
        await Assert.That(chosen.Result.Pipeline).IsNotNull().Because(chosen.Diagnostics);
        await Assert.That(File.Exists(Path.Combine(folder.Path, "docs/drafts/a.txt"))).IsEqualTo(written);
        await Assert.That(chosen.At("Errors").OfType<NotCleared>().Any(e => e.Error.Contains("is marked benign", StringComparison.Ordinal))).IsEqualTo(!written);

        var named = await TestRun.Start(Text($"{folder.Path}/docs/b.txt"), run: false, marks: marks);
        if (written)
            await Assert.That(named.Diagnostics).IsEmpty();
        else
            await Assert.That(named.Diagnostics).Contains($"error: What reaches Save is {level}, from Prose on line 1, and ").And.Contains("is marked benign, so only what's been called benign goes there.");

        // The rest of the disk is as it was.
        await Assert.That((await TestRun.Start(Text($"{folder.Path}/other/b.txt"), run: false, marks: marks)).Diagnostics).IsEmpty();
    }

    [Test]
    public async Task What_comes_from_a_public_place_isnt_benign_for_that()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("a.txt", "a");
        var run = await TestRun.Start($"""
            Interval 1ms count=1
                Fetch "{file}"
                    Sink
            """, marks: Marked(folder, $"files {folder.Path} benign"));

        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Unmarked);
    }

    // ---- Changes, and a list that can't be read ----

    [Test]
    public async Task Running_pipelines_follow_the_list_and_keep_what_it_said_if_it_cant_be_read()
    {
        using var meep = await Shop();
        var list = new MarkList(meep.Path);
        var log = new List<string>();
        var marks = MarksSource.In(meep.Path, log.Add);
        var time = new FakeTime();
        await using var running = TestRun.Begin("""
            Interval 1h
                Query "SELECT count(*) AS N FROM Orders" database="shop"
                    Sink
            """, meepFolder: meep.Path, time: time, marks: marks);

        async Task<Sensitivity> Next(int number)
        {
            await Wait.Until(() => running.Run.At("Sink").Count == number);
            await running.Quiet();
            return running.Run.At("Sink")[^1].Sensitivity;
        }

        await Assert.That(await Next(1)).IsEqualTo(Unmarked);

        list.Change(m => m.And(new Marks([PlaceMark.Database("shop", Classified, meep.Path, meep.Path)])));
        marks.Reload();
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(await Next(2)).IsEqualTo(Classified);

        await File.AppendAllTextAsync(list.Path, "nonsense\n");
        marks.Reload();
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(await Next(3)).IsEqualTo(Classified);
        await Assert.That(log.Last()).Contains("isn't a mark").And.Contains("those running keep the marks they had");

        // Nothing new loads meanwhile, whatever it does.
        var refused = await TestRun.Start("""
            Interval 1ms count=1
                Sink
            """, marks: marks);
        await Assert.That(refused.Result.Pipeline).IsNull();
        await Assert.That(refused.Diagnostics).Contains("isn't a mark");
    }

    // ---- What the loader says ----

    [Test]
    public async Task The_loader_follows_what_comes_from_marked_places()
    {
        using var meep = new TemporaryFolder();
        using var folder = new TemporaryFolder();
        var marks = Marked(meep, "database shop compromising", $"database {folder.Path}/clinic.db compromising", $"files {folder.Path}/notes/** classified");
        var run = await TestRun.Start($$"""
            Interval 1ms count=1
                Query "SELECT 1 AS N" database="shop"
                    Send "http://example.com/"
                Query "SELECT 1 AS N" file="{{folder.Path}}/clinic.db"
                    Learn "topics" class="a"
                Fetch "{{folder.Path}}/notes/a.txt"
                    Save "{{folder.Path}}/out.txt"
                Fetch "{{folder.Path}}/{msg.Count}.txt"
                    Save "{{folder.Path}}/other.txt"
            """, run: false, meepFolder: meep.Path, marks: marks);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics)
            .Contains("error: What reaches Send is compromising, from Query on line 2, which reads database shop, and the connection to example.com isn't encrypted")
            .And.Contains("error: What reaches Learn is compromising, from Query on line 4")
            .And.Contains("error: What reaches Save is classified, from Fetch on line 6")
            // It may choose a marked file or not.
            .And.Contains("warning: What reaches Save can be classified, from Fetch on line 8");
    }

    [Test]
    [Arguments("", "database=\"other\"", "", "warning: ", "meep mark database other compromising")]
    [Arguments("", "", "", "warning: ", "meep mark database test compromising")]
    [Arguments("", "database=\"other\"", "@clear=compromising", "", "")]
    [Arguments("database other compromising", "database=\"other\"", "", "", "")]
    [Arguments("database other delicate", "database=\"other\"", "", "error: ", "meep mark database other compromising")]
    public async Task Storing_whats_compromising_where_nothing_says_so_gets_a_warning(string mark, string where, string clear, string severity, string says)
    {
        using var meep = new TemporaryFolder();
        var run = await TestRun.Start($"""
            Prose "swordfish" @sensitivity=compromising
                Insert into Kept text=msg.Text {where} {clear}
            """, run: false, meepFolder: meep.Path, marks: Marked(meep, mark));

        if (severity.Length == 0)
            await Assert.That(run.Diagnostics).IsEmpty();
        else
            await Assert.That(run.Diagnostics).Contains(severity).And.Contains(says);
    }

    private const string Defaults = "defaults\n    sensitive-databases = \"classified shop\"\n\n";

    private const string Stores = "Prose \"swordfish\" @sensitivity=classified\n    Insert into Kept database=\"shop\" text=msg.Text";

    [Test]
    public async Task A_pipeline_can_mark_places_for_itself_alone()
    {
        using var meep = await Shop();
        using var folder = new TemporaryFolder();
        string Text(string databases, string files) => $"""
            defaults
                sensitive-databases = "{databases}"
                sensitive-files = "{files}"

            Interval 1ms count=1
                Query "SELECT 1 AS N" database="shop"
                    Sink as Rows
                Fetch "{folder.Path}/a.txt"
                    Sink as Files
            """;
        folder.Write("a.txt", "a");

        // The higher counts, whichever it is.
        var raised = await TestRun.Start(Text("classified shop, delicate other", $"compromising {folder.Path}/*.txt"), meepFolder: meep.Path, marks: Marked(meep, "database shop compromising"));
        await Assert.That(raised.At("Rows").Single().Sensitivity).IsEqualTo(Classified).Because(raised.Diagnostics);
        await Assert.That(raised.At("Files").Single().Sensitivity).IsEqualTo(Compromising);
        var not = await TestRun.Start(Text("delicate shop", $"compromising {folder.Path}/*.txt"), meepFolder: meep.Path, marks: Marked(meep, "database shop compromising"));
        await Assert.That(not.At("Rows").Single().Sensitivity).IsEqualTo(Compromising);

        // It can say where its own messages may go, but not raise what this machine's list says may be there, since other
        // pipelines read that.
        async Task<string> Storing(MarksSource marks) => (await TestRun.Start(Defaults + Stores, run: false, meepFolder: meep.Path, marks: marks)).Diagnostics;
        await Assert.That(await Storing(MarksSource.None)).IsEmpty();
        await Assert.That(await Storing(Marked(meep, "database shop compromising"))).Contains("error: ").And.Contains("database shop is marked compromising");

        await Assert.That((await TestRun.Start(Text("shop", "benign ~/a"), run: false, meepFolder: meep.Path)).Diagnostics)
            .Contains("sensitive-databases needs a level and then what's at that level").And.Contains("benign says that it isn't");
        await Assert.That((await TestRun.Start(Text("secret shop", ""), run: false, meepFolder: meep.Path)).Diagnostics)
            .Contains("secret isn't a level");
    }

    // ---- meep mark ----

    private static async Task<(int Code, string Said)> Meep(string home, params string[] arguments)
    {
        var said = new StringWriter();
        var code = await Wait.For(MeepCommand.RunAsync(arguments, said, said, home, CancellationToken.None));
        return (code, said.ToString());
    }

    [Test]
    public async Task Meep_mark_marks_lists_lowers_and_removes()
    {
        using var meep = await Shop();
        var nothing = await Meep(meep.Path, "mark", "list");
        await Assert.That(nothing.Said).Contains("Nothing is marked.");

        var marked = await Meep(meep.Path, "mark", "database", "shop", "compromising");
        await Assert.That(marked.Code).IsEqualTo(0);
        await Assert.That(marked.Said).Contains("Marked database shop compromising.").And.DoesNotContain("no such database");
        // One that isn't there may be a mistake in its name.
        var early = await Meep(meep.Path, "mark", "database", "shp", "Classified");
        await Assert.That(early.Code).IsEqualTo(0);
        await Assert.That(early.Said).Contains("There's no such database yet");

        var lower = await Meep(meep.Path, "mark", "database", "shop", "delicate");
        await Assert.That(lower.Code).IsEqualTo(1);
        await Assert.That(lower.Said).Contains("add --lower");
        await Assert.That((await Meep(meep.Path, "mark", "list")).Said).Contains("database shop  compromising").And.Contains("database shp   classified  (not there yet)");
        await Assert.That((await Meep(meep.Path, "mark", "database", "shop", "delicate", "--lower")).Said).Contains("It was compromising.");

        await Assert.That((await Meep(meep.Path, "mark", "files", "~/Medical/**", "classified")).Code).IsEqualTo(0);
        await Assert.That((await Meep(meep.Path, "mark", "remove", "files", "~/Medical/**")).Said).Contains("which was classified");
        await Assert.That((await Meep(meep.Path, "mark", "remove", "database", "shp")).Code).IsEqualTo(0);
        await Assert.That((await Meep(meep.Path, "mark", "remove", "database", "shp")).Code).IsEqualTo(1);
        await Assert.That(new MarkList(meep.Path).Load().All.Single().ToString()).IsEqualTo("database shop delicate");

        // Neither way between public and sensitive is a slip away.
        await Assert.That((await Meep(meep.Path, "mark", "database", "shop", "benign")).Said).Contains("add --lower");
        await Assert.That((await Meep(meep.Path, "mark", "database", "shop", "benign", "--lower")).Said).Contains("nothing there but what's been called benign");
        var closed = await Meep(meep.Path, "mark", "database", "shop", "classified");
        await Assert.That(closed.Code).IsEqualTo(1);
        await Assert.That(closed.Said).Contains("take that mark off first");
    }

    [Test]
    [Arguments(2, "nobody has said how sensitive", "database", "shop", "unmarked")]
    [Arguments(2, "secret isn't a level", "database", "shop", "secret")]
    [Arguments(2, "Put the pattern in quotes", "files", "a.txt", "b.txt", "classified")]
    [Arguments(2, "Usage:", "database", "shop")]
    [Arguments(1, "can't be a database's name", "database", ".hidden", "classified")]
    public async Task Meep_mark_says_whats_wrong(int code, string says, params string[] arguments)
    {
        using var meep = new TemporaryFolder();
        var ran = await Meep(meep.Path, ["mark", .. arguments]);

        await Assert.That(ran.Code).IsEqualTo(code);
        await Assert.That(ran.Said).Contains(says);
        await Assert.That(File.Exists(Path.Combine(meep.Path, "marks"))).IsFalse();
    }

    [Test]
    public async Task Check_goes_by_the_marks_in_Meeps_folder()
    {
        using var meep = await Shop();
        var file = meep.Write("p.meep", """
            Interval 1h
                Query "SELECT Customer FROM Orders" database="shop"
                    Send "https://example.com/"
            """);
        await Assert.That((await Meep(meep.Path, "check", file)).Code).IsEqualTo(0);

        await Meep(meep.Path, "mark", "database", "shop", "compromising");
        var marked = await Meep(meep.Path, "check", file);
        await Assert.That(marked.Code).IsEqualTo(1);
        await Assert.That(marked.Said).Contains("which reads database shop");
    }

    [Test]
    public async Task The_daemon_names_the_lines_a_mark_stops()
    {
        await using var lab = await DaemonLab.StartAsync(("shop.meep", """
            Interval 1h
                Query "SELECT 1 AS N" database="shop"
                    Send "https://example.com/"
            """), ("other.meep", "Interval 1h"));
        await lab.WaitFor("shop", "running");
        await lab.WaitFor("other", "running");
        await Assert.That(await lab.Client.MarkEffectsAsync()).IsEmpty();

        new MarkList(lab.Home).Change(marks => marks.And(new Marks([PlaceMark.Database("shop", Compromising, lab.Home, lab.Home)])));
        var effects = await lab.Client.MarkEffectsAsync();

        await Assert.That(effects.Single().Pipeline).IsEqualTo("shop");
        await Assert.That(effects.Single().Problems.Single()).Contains("shop.meep(3,").And.Contains("error: What reaches Send is compromising");
        // It runs on all the same, with each message judged as it comes.
        await lab.WaitFor("shop", "running");
        await Assert.That(lab.Log.ToString()).Contains("[marks]");
    }

    [Test]
    public async Task Meep_mark_asks_its_folders_own_daemon()
    {
        using var home = DaemonLab.ShortFolder();
        await using var lab = await DaemonLab.StartAsync(options => options with { Plugins = options.Plugins with { Home = home.Path }, SocketPath = null }, ("shop.meep", """
            Interval 1h
                Query "SELECT 1 AS N" database="shop"
                    Send "https://example.com/"
            """));
        await lab.WaitFor("shop", "running");

        var marked = await Meep(home.Path, "mark", "database", "shop", "compromising");
        await Assert.That(marked.Code).IsEqualTo(0);
        await Assert.That(marked.Said).Contains("shop is running, and this changes what it can do:").And.Contains("What reaches Send is compromising");
        // Only what a change adds is said.
        await Assert.That((await Meep(home.Path, "mark", "database", "elsewhere", "compromising")).Said).DoesNotContain("What reaches Send");
    }

    // Reads a file for the first message, asks for it only as a key for the second, and has more to say once both are done with.
    [ChecksPermission(MeepPermissions.FilesRead, "the file")]
    [Emits(typeof(Said))]
    private sealed class Peeker(string file) : AInflection<Message>
    {
        private int _count;

        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.DemandFile(MeepPermissions.FilesRead, message, file, carryMark: _count++ == 0);
            context.Emit(new Said("one", ""));
            if (_count == 2)
                context.Keep(message); // so the pipeline flushes it before it ends
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            context.Emit(new Said("all", ""));
            return ValueTask.CompletedTask;
        }
    }
}

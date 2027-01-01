using System.Runtime.Versioning;
using System.Text;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Shared;
using Meep2.Tests.Support;
using static System.IO.UnixFileMode;

namespace Meep2.Tests;

/// <summary>
/// Files replaced whole, as <c>Save mode=overwrite</c> and saved trees are (whole-files.md): nothing that stops a write
/// part-way leaves a file cut short, and what was true of the file before stays true.
/// </summary>
public class WholeFileTests
{
    private const UnixFileMode Shared = UserRead | UserWrite | GroupRead | OtherRead;

    // Longer than any buffer it's written through, so some of it is on the disk before the end of it is reached.
    private static readonly string s_long = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i}\n"));

    private static Task WriteAsync(string path, string text, WholeFileReaders readers = WholeFileReaders.AsUsual) =>
        WholeFile.WriteAsync(path, readers, (stream, cancel) => stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancel).AsTask());

    // Writes to a file that's there, and makes sure it was replaced, rather than written over as what can't be is.
    private static async Task Replaces(string path, string text)
    {
        var before = await File.ReadAllTextAsync(path);
        string? meanwhile = null;
        await WholeFile.WriteAsync(path, WholeFileReaders.AsUsual, async (stream, cancel) =>
        {
            meanwhile = await File.ReadAllTextAsync(path, cancel);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancel);
        });
        await Assert.That(meanwhile).IsEqualTo(before);
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(text);
    }

    private static async Task<TestRun> Save(string path, string text, string more = "", string above = "")
    {
        var run = await TestRun.Start($$"""
            {{above}}
            Prose "{{ProseSource.Hold(text)}}" {{more}}
                Save "{{path}}" mode=overwrite
                    Sink @errors
            """);
        await Assert.That(run.Diagnostics).IsEmpty();
        return run;
    }

    private static async Task Saves(string path, string text, string more = "", string above = "")
    {
        var run = await Save(path, text, more, above);
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Select(e => e.Error)).IsEmpty();
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(text);
    }

    private static IEnumerable<string> Names(string folder) => Directory.EnumerateFileSystemEntries(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal);

    private static async Task<string> Run(string program, params string[] arguments)
    {
        var result = await ProgramRunner.RunAsync(program, arguments);
        await Assert.That(result.ExitCode).IsEqualTo(0).Because(result.Error);
        return result.Output;
    }

    // ---- Stopped part-way ----

    [Test]
    public async Task The_old_file_is_whole_until_the_new_one_is()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");

        // What's there while it's being written is what being killed then would leave.
        string? meanwhile = null;
        IReadOnlyList<string> names = [];
        await WholeFile.WriteAsync(path, WholeFileReaders.AsUsual, async (stream, cancel) =>
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(s_long), cancel);
            await stream.FlushAsync(cancel);
            meanwhile = await File.ReadAllTextAsync(path, cancel);
            names = [.. Names(folder.Path)];
            await stream.WriteAsync("the end"u8.ToArray(), cancel);
        });

        await Assert.That(meanwhile).IsEqualTo("before");
        await Assert.That(names.Count).IsEqualTo(2);
        await Assert.That(names.Count(name => WholeFile.IsTemporary(name))).IsEqualTo(1);
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(s_long + "the end");
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["note.md"]);
    }

    [Test]
    public async Task Cancelling_leaves_the_old_file_and_nothing_else()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        using var cancelling = new CancellationTokenSource();

        await Assert.That(async () => await WholeFile.WriteAsync(path, WholeFileReaders.AsUsual, async (stream, cancel) =>
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(s_long), cancel);
            await cancelling.CancelAsync();
            await stream.WriteAsync("the end"u8.ToArray(), cancel);
        }, cancellationToken: cancelling.Token)).Throws<OperationCanceledException>();

        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("before");
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["note.md"]);
    }

    [Test]
    [Arguments("before")]
    [Arguments(null)]
    public async Task A_save_that_fails_part_way_leaves_what_was_there(string? before)
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "note.md");
        if (before is not null)
            await File.WriteAllTextAsync(path, before);

        // Half a surrogate pair can't be written as UTF-8, which is found only once it's reached.
        var run = await Save(path, s_long + "\ud83d");

        await Assert.That(run.At("Sink").OfType<ErrorMessage>()).IsNotEmpty();
        await Assert.That(Names(folder.Path)).IsEquivalentTo(before is null ? [] : new[] { "note.md" });
        if (before is not null)
            await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(before);
    }

    [Test]
    public async Task Two_writers_at_once_leave_all_of_what_one_wrote()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "note.md");
        var texts = Enumerable.Range(0, 20).Select(i => string.Concat(Enumerable.Repeat($"{i}\n", 20_000 + i))).ToList();

        await Task.WhenAll(texts.Select(text => Task.Run(() => WriteAsync(path, text))));

        await Assert.That(texts.Contains(await File.ReadAllTextAsync(path))).IsTrue();
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["note.md"]);
    }

    // ---- What was true of the file stays true ----

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_file_keeps_its_permissions()
    {
        Skip.When(OperatingSystem.IsWindows(), "Files have no modes there.");
        using var folder = new TemporaryFolder();
        foreach (var mode in new[] { Shared, UserRead | UserWrite, UserRead | UserWrite | UserExecute | GroupWrite | OtherExecute })
        {
            var path = folder.Write($"{(int)mode}.txt", "before");
            File.SetUnixFileMode(path, mode);
            await Replaces(path, "after");
            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(mode);

            // What's compromising doesn't change them either, as others may need to read it (Q848).
            await Saves(path, "after that", "@sensitivity=compromising");
            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(mode);
        }
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_new_file_has_the_usual_permissions_and_one_for_a_compromising_message_is_yours_alone()
    {
        Skip.When(OperatingSystem.IsWindows(), "Files have no modes there.");
        using var folder = new TemporaryFolder();
        var usual = File.GetUnixFileMode(folder.Write("usual.txt", ""));

        await Saves(Path.Combine(folder.Path, "new.txt"), "text");
        await Assert.That(File.GetUnixFileMode(Path.Combine(folder.Path, "new.txt"))).IsEqualTo(usual);
        await Saves(Path.Combine(folder.Path, "private.txt"), "text", "@sensitivity=compromising");
        await Assert.That(File.GetUnixFileMode(Path.Combine(folder.Path, "private.txt"))).IsEqualTo(PrivateFolders.File);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task What_others_may_not_read_isnt_open_to_them_while_its_written()
    {
        Skip.When(OperatingSystem.IsWindows(), "Files have no modes there.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("private.txt", "before");
        File.SetUnixFileMode(path, PrivateFolders.File);
        foreach (var (at, readers) in new[] { (path, WholeFileReaders.AsUsual), (Path.Combine(folder.Path, "new.txt"), WholeFileReaders.YouAloneIfNew), (folder.Write("tree.json", "{}"), WholeFileReaders.YouAlone) })
        {
            UnixFileMode? meanwhile = null;
            await WholeFile.WriteAsync(at, readers, (_, _) =>
            {
                meanwhile = File.GetUnixFileMode(Directory.EnumerateFiles(folder.Path).Single(WholeFile.IsTemporary));
                return Task.CompletedTask;
            });
            await Assert.That(meanwhile).IsEqualTo(PrivateFolders.File);
            await Assert.That(File.GetUnixFileMode(at)).IsEqualTo(PrivateFolders.File);
        }
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_file_keeps_its_group()
    {
        Skip.When(OperatingSystem.IsWindows(), "Files have no groups there.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        var usual = FileStatus.Of(path)!.Value.Group;
        var other = (await Run("id", "-G")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse).FirstOrDefault(group => group != usual, usual);
        Skip.When(other == usual, "This user is in one group only.");
        await Run("chgrp", $"{other}", path);

        await Replaces(path, "after");
        await Assert.That(FileStatus.Of(path)!.Value.Group).IsEqualTo(other);
    }

    [Test]
    public async Task A_file_on_a_Mac_keeps_its_access_control_list_and_attributes()
    {
        Skip.Unless(OperatingSystem.IsMacOS(), "Only a Mac has these commands.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        await Run("chmod", "+a", "everyone deny execute", path);
        await Run("xattr", "-w", "com.example.kept", "yes", path);

        await Replaces(path, "after");

        await Assert.That(await Run("ls", "-le", path)).Contains("group:everyone deny execute");
        await Assert.That((await Run("xattr", "-p", "com.example.kept", path)).Trim()).IsEqualTo("yes");
    }

    // A rename needs the right to delete both files, and so does clearing up after one that's refused.
    [Test]
    public async Task On_a_Mac_what_may_not_be_deleted_is_written_over_and_nothing_is_left_behind()
    {
        Skip.Unless(OperatingSystem.IsMacOS(), "Only a Mac has these lists.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        await Run("chmod", "+a", "everyone deny delete", path);
        await Run("chmod", "+a", "everyone deny delete,file_inherit", folder.Path);
        try
        {
            await Saves(path, "after");
            await Saves(Path.Combine(folder.Path, "new.md"), "text");
            await Assert.That(Names(folder.Path)).IsEquivalentTo(["new.md", "note.md"]);
        }
        finally
        {
            await Run("chmod", "-R", "-N", folder.Path);
        }
    }

    [Test]
    public async Task A_file_on_Linux_keeps_its_access_control_list()
    {
        Skip.Unless(OperatingSystem.IsLinux() && File.Exists("/usr/bin/setfacl"), "This needs Linux's setfacl.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        await Run("setfacl", "-m", "u:nobody:r", path);
        var before = await Run("getfacl", "-c", "-p", path);

        await Replaces(path, "after");

        await Assert.That(await Run("getfacl", "-c", "-p", path)).IsEqualTo(before);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_read_only_file_isnt_replaced()
    {
        Skip.When(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Root may write anything.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        File.SetUnixFileMode(path, UserRead | GroupRead);

        var run = await Save(path, "after");

        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error).IsEqualTo($"Couldn't save to {path}: Access to the path '{path}' is denied.");
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("before");
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["note.md"]);
    }

    // ---- Links ----

    [Test]
    public async Task A_symbolic_link_stays_and_the_file_it_leads_to_is_replaced()
    {
        using var folder = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "kept"));
        Directory.CreateDirectory(Path.Combine(folder.Path, "links"));
        var target = folder.Write(Path.Combine("kept", "note.md"), "before");
        var link = Path.Combine(folder.Path, "links", "note.md");
        File.CreateSymbolicLink(link, "second.md");
        File.CreateSymbolicLink(Path.Combine(folder.Path, "links", "second.md"), "../kept/note.md");

        await Replaces(link, "before, by its link");
        await Saves(link, "after");

        await Assert.That(new FileInfo(link).LinkTarget).IsEqualTo("second.md");
        await Assert.That(new FileInfo(target).LinkTarget).IsNull();
        await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("after");
        await Assert.That(Names(Path.Combine(folder.Path, "links"))).IsEquivalentTo(["note.md", "second.md"]);
        await Assert.That(Names(Path.Combine(folder.Path, "kept"))).IsEquivalentTo(["note.md"]);
    }

    [Test]
    public async Task A_link_to_a_file_that_isnt_there_makes_it()
    {
        using var folder = new TemporaryFolder();
        var link = Path.Combine(folder.Path, "link.md");
        File.CreateSymbolicLink(link, "note.md");

        await Saves(link, "text");

        await Assert.That(new FileInfo(link).LinkTarget).IsEqualTo("note.md");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(folder.Path, "note.md"))).IsEqualTo("text");
    }

    [Test]
    public async Task A_files_other_names_go_on_leading_to_it()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        var other = Path.Combine(folder.Path, "other.md");
        File.CreateHardLink(other, path);

        await Saves(path, "after");

        await Assert.That(await File.ReadAllTextAsync(other)).IsEqualTo("after");
    }

    // ---- What can't be replaced ----

    [Test]
    public async Task A_named_pipe_is_written_to()
    {
        Skip.When(OperatingSystem.IsWindows(), "Named pipes aren't files there.");
        using var folder = new TemporaryFolder();
        var pipe = Path.Combine(folder.Path, "pipe");
        await Run("mkfifo", pipe);

        var reading = Task.Run(() => File.ReadAllText(pipe));
        var run = await Save(pipe, "through the pipe");

        await Assert.That(run.At("Sink")).IsEmpty();
        await Assert.That(await reading.WaitAsync(Wait.Limit)).IsEqualTo("through the pipe");
        await Assert.That(FileStatus.Of(pipe)!.Value.IsRegular).IsFalse();
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["pipe"]);
    }

    // As /dev/stdout is, when the output is sent to a file: the system calls it a regular one.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_open_file_is_written_to_by_its_number(bool throughLink)
    {
        Skip.When(OperatingSystem.IsWindows(), "Open files have no paths there.");
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "output.txt");
        await using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        var number = $"/dev/fd/{output.SafeFileHandle.DangerousGetHandle()}";
        var link = Path.Combine(folder.Path, "link");
        File.CreateSymbolicLink(link, number);

        await WriteAsync(throughLink ? link : number, "from Meep");

        // Whoever has it open sees it, which they wouldn't if another had taken its place.
        output.Position = 0;
        using var reader = new StreamReader(output);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("from Meep");
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["link", "output.txt"]);
    }

    [Test]
    public async Task A_device_is_written_to()
    {
        Skip.When(OperatingSystem.IsWindows(), "There's no /dev/null.");
        var run = await Save("/dev/null", "nothing");
        await Assert.That(run.At("Sink")).IsEmpty();
        await Assert.That(FileStatus.Of("/dev/null")!.Value.IsRegular).IsFalse();
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task Where_a_new_file_cant_be_made_one_thats_there_is_written_over()
    {
        Skip.When(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Root may write anywhere.");
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before, and longer than what comes after");
        File.SetUnixFileMode(folder.Path, UserRead | UserExecute);
        try
        {
            await Saves(path, "after");

            // One that isn't there can't be made, and the error names it, rather than a temporary file.
            var missing = Path.Combine(folder.Path, "new.md");
            var run = await Save(missing, "text");
            await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error).IsEqualTo($"Couldn't save to {missing}: Access to the path '{missing}' is denied.");
        }
        finally
        {
            File.SetUnixFileMode(folder.Path, PrivateFolders.Folder);
        }
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["note.md"]);
    }

    // ---- Waiting for the disk ----

    // Whether the disk has it can't be seen from here, but everything that waiting does is done, on all it's done to.
    [Test]
    public async Task Waiting_for_the_disk_saves_the_same()
    {
        using var folder = new TemporaryFolder();
        var deep = Path.Combine(folder.Path, "made", "for", "it");
        var linked = Path.Combine(folder.Path, "link.txt");
        File.CreateSymbolicLink(linked, "linked.txt");
        var run = await TestRun.Start($$"""
            Prose "text" times=3
                Save "{{deep}}/last.txt" mode=overwrite wait-for-disk=true
                    Sink as A @errors
                Save "{{deep}}/all.txt" wait-for-disk=true
                    Sink as B @errors
                Save "{{linked}}" wait-for-disk=true
                    Sink as C @errors
            Prose "secret" times=2 @sensitivity=compromising
                Save "{{folder.Path}}/private/all.txt" wait-for-disk=true
                    Sink as D @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.Received.Select(r => r.Message).OfType<ErrorMessage>().Select(e => e.Error)).IsEmpty();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(deep, "last.txt"))).IsEqualTo("text");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(deep, "all.txt"))).IsEqualTo("text\ntext\ntext\n");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(folder.Path, "linked.txt"))).IsEqualTo("text\ntext\ntext\n");
        await Assert.That(new FileInfo(linked).LinkTarget).IsEqualTo("linked.txt");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(folder.Path, "private", "all.txt"))).IsEqualTo("secret\nsecret\n");
        await Assert.That(Names(deep)).IsEquivalentTo(["all.txt", "last.txt"]);
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(File.GetUnixFileMode(Path.Combine(folder.Path, "private"))).IsEqualTo(PrivateFolders.Folder);
            await Assert.That(File.GetUnixFileMode(Path.Combine(folder.Path, "private", "all.txt"))).IsEqualTo(PrivateFolders.File);
        }
    }

    [Test]
    [Arguments("overwrite")]
    [Arguments("append")]
    public async Task What_has_no_disk_isnt_waited_for(string mode)
    {
        Skip.When(OperatingSystem.IsWindows(), "Named pipes aren't files there.");
        using var folder = new TemporaryFolder();
        var pipe = Path.Combine(folder.Path, "pipe");
        await Run("mkfifo", pipe);
        var reading = Task.Run(() => File.ReadAllText(pipe));

        var run = await TestRun.Start($$"""
            Prose "text"
                Save "{{pipe}}" mode={{mode}} wait-for-disk=true
                    Sink @errors
                Save "/dev/null" mode={{mode}} wait-for-disk=true
                    Sink @errors
            """);

        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Select(e => e.Error)).IsEmpty();
        await Assert.That((await reading.WaitAsync(Wait.Limit)).TrimEnd()).IsEqualTo("text");
    }

    // ---- The rest of Meep ----

    [Test]
    public async Task Permission_is_needed_for_the_file_named_and_nothing_else()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        await Saves(path, "after", above: $"#holds \"meep.files.write:{path}\"");

        var other = folder.Write("other.md", "before");
        var run = await Save(other, "after", above: $"#holds \"meep.files.write:{path}\"");
        await Assert.That(run.At("Sink").Single()).IsTypeOf<Meep2.SDK.Security.PermissionDenied>();
        await Assert.That(await File.ReadAllTextAsync(other)).IsEqualTo("before");
    }

    [Test]
    [Arguments("", "")]
    [Arguments("/*.md", "")]
    [Arguments("/**", "hidden=true")]
    public async Task Watch_sees_a_file_changed_and_never_the_temporary_one(string pattern, string hidden)
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");
        var left = folder.Write($".meep-{Guid.NewGuid():N}.saving", "left behind by one that was killed");
        await using var running = TestRun.Begin($$"""
            Watch '{{folder.Path}}{{pattern}}' existing=true settle=50ms {{hidden}}
                Sink
            """);
        await running.Quiet();
        IReadOnlyList<FileEvent> Events() => [.. running.Run.At("Sink").OfType<FileEvent>()];
        await Wait.Until(() => Events().Count >= 1);

        // Slow enough that the temporary file is there for longer than a file is given to settle.
        await WholeFile.WriteAsync(path, WholeFileReaders.AsUsual, async (stream, cancel) =>
        {
            await stream.WriteAsync("after, "u8.ToArray(), cancel);
            await stream.FlushAsync(cancel);
            await Task.Delay(400, cancel);
            await stream.WriteAsync("at last"u8.ToArray(), cancel);
        });
        await Wait.Until(() => Events().Count >= 2);
        await Task.Delay(300);

        await Assert.That(Events().Select(e => (e.Name, e.Event, e.Size))).IsEquivalentTo(
            new[] { ("note.md", FileEventKind.Found, 6L), ("note.md", FileEventKind.Changed, 14L) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(File.Exists(left)).IsTrue();
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_saved_tree_is_yours_alone_whatever_it_was_and_a_link_to_it_stays()
    {
        Skip.When(OperatingSystem.IsWindows(), "Files have no modes there.");
        using var folder = new TemporaryFolder();
        var link = Path.Combine(folder.Path, "topics.json");
        var tree = BayesTree.Open(link);
        tree.Learn("Science", "gravity waves");
        await tree.SaveAsync();
        var target = Path.Combine(folder.Path, "elsewhere.json");
        File.Move(link, target);
        File.SetUnixFileMode(target, Shared);
        File.CreateSymbolicLink(link, "elsewhere.json");

        tree.Learn("Science", "dark matter");
        await tree.SaveAsync();

        await Assert.That(new FileInfo(link).LinkTarget).IsEqualTo("elsewhere.json");
        await Assert.That(File.GetUnixFileMode(target)).IsEqualTo(PrivateFolders.File);
        await Assert.That(await File.ReadAllTextAsync(target)).Contains("dark");
        await Assert.That(Names(folder.Path)).IsEquivalentTo(["elsewhere.json", "topics.json"]);
    }
}

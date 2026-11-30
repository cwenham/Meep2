using Meep2.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests.Scripting;

/// <summary>What a script may do on the machine: its holds=, and the meep library (scripts, step 4).</summary>
public class ScriptHoldsTests
{
    private static IReadOnlyList<string> Texts(TestRun run, string module = "Sink") => [.. run.At(module).OfType<TextMessage>().Select(m => m.ToText())];

    private static PermissionDenied Denial(TestRun run, string module = "Refused") => run.At(module).OfType<PermissionDenied>().Single();

    [Test]
    public async Task A_script_reads_a_file_its_holds_and_its_message_allow()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "note.txt"), "# Shopping\nmilk");

        var run = await TestRun.Start($"""
            script Title lua holds="meep.files.read:{folder.Path}/**"
                local text = meep.read("{folder.Path}/note.txt")
                return text:match("^# (.-)\n")
            Numbers to=1
                Calc Title
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["Shopping"]);
    }

    [Test]
    public async Task A_script_holds_nothing_unless_it_says_and_only_what_it_says()
    {
        using var folder = new TemporaryFolder();
        using var other = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "a.txt"), "a");
        File.WriteAllText(Path.Combine(other.Path, "b.txt"), "b");

        var run = await TestRun.Start($"""
            script Narrow lua holds="meep.files.read:{folder.Path}/**"
                return meep.read("{other.Path}/b.txt")
            Numbers to=1
                Calc lua'return meep.read("{folder.Path}/a.txt")' as Inline
                    Sink as InlineRefused @errors
                Calc Narrow
                    Sink as Refused @errors
            """);

        await Assert.That(Denial(run, "InlineRefused").Needed.Single()).IsEqualTo(PermissionName.Parse("meep.files.read"));
        await Assert.That(Denial(run, "InlineRefused").Reasons.Single()).StartsWith("script holds none of Meep's permissions, so it can't use meep.files.read on");
        await Assert.That(Denial(run).Reasons.Single()).StartsWith($"Narrow holds only meep.files.read:{folder.Path}/**, which doesn't allow meep.files.read on");
    }

    [Test]
    public async Task A_link_out_of_a_scripts_scope_is_refused()
    {
        using var folder = new TemporaryFolder();
        using var outside = new TemporaryFolder();
        File.WriteAllText(Path.Combine(outside.Path, "secret.txt"), "secret");
        File.CreateSymbolicLink(Path.Combine(folder.Path, "link.txt"), Path.Combine(outside.Path, "secret.txt"));

        var run = await TestRun.Start($"""
            script Follow lua holds="meep.files.read:{folder.Path}/**"
                return meep.read("{folder.Path}/link.txt")
            Numbers to=1
                Calc Follow
                    Sink
                    Sink as Refused @errors
            """);

        await Assert.That(Texts(run)).IsEmpty();
        await Assert.That(Denial(run).Reasons.Single()).Contains("doesn't allow meep.files.read");
    }

    [Test]
    public async Task A_script_never_does_more_than_its_message_holds()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "a.txt"), "a");

        var run = await TestRun.Start($"""
            #holds "meep.scripts.run:lua"
            script Reader lua holds="meep.files.read"
                return meep.read("{folder.Path}/a.txt")
            Numbers to=1
                Calc Reader
                    Sink as Refused @errors
            """);

        await Assert.That(Denial(run).Needed.Single()).IsEqualTo(PermissionName.Parse("meep.files.read"));
        await Assert.That(Denial(run).Reasons.Single()).DoesNotContain("Reader holds");
    }

    [Test]
    public async Task Meeps_own_folder_is_out_of_every_scripts_reach()
    {
        using var meep = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(meep.Path, "trust"));
        File.WriteAllText(Path.Combine(meep.Path, "trust", "authorities"), "key");

        var run = await TestRun.Start($"""
            script Peek lua holds="meep.files.read"
                return meep.read("{meep.Path}/trust/authorities")
            Numbers to=1
                Calc Peek
                    Sink as Refused @errors
            """, meepFolder: meep.Path);

        await Assert.That(Denial(run).Reasons.Single()).Contains("Meep's own folder");
    }

    [Test]
    public async Task A_refusal_the_script_catches_is_the_scripts_to_handle()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Calc lua'local ok = pcall(meep.read, "/etc/hosts") return ok and "read" or "refused"'
                    Sink
            """);

        await Assert.That(Texts(run)).IsEquivalentTo(["refused"]);
    }

    [Test]
    public async Task A_script_asks_and_demands_permissions_of_its_message()
    {
        var run = await TestRun.Start("""
            script Asks lua holds="meep.files.read"
                return tostring(meep.holds("meep.files.read")) .. "," .. tostring(meep.holds("meep.files.write")) .. "," .. tostring(meep.holds("ReadNotes"))
            Numbers to=1
                Calc Asks
                    Sink
                Calc lua'meep.demand("ReadNotes") return 1'
                    Sink as Refused @errors
            """);

        await Assert.That(Texts(run)).IsEquivalentTo(["true,false,false"]);
        await Assert.That(Denial(run).Needed.Single()).IsEqualTo(PermissionName.Parse("ReadNotes"));
    }

    [Test]
    public async Task A_file_too_big_for_the_scripts_memory_isnt_read()
    {
        using var folder = new TemporaryFolder();
        var big = Path.Combine(folder.Path, "big.bin");
        using (var stream = File.Create(big))
            stream.SetLength(20 * 1024 * 1024);

        var run = await TestRun.Start($"""
            script Gulp lua holds="meep.files.read:{folder.Path}/**"
                return #meep.read("{big}")
            Numbers to=1
                Calc Gulp
                    Sink as Failed @errors
            """);

        await Assert.That(run.At("Failed").OfType<Meep2.SDK.Messages.ErrorMessage>().Single().Error).Contains("more than the");
    }

    [Test]
    public async Task Holds_lists_only_meeps_own_permissions()
    {
        var run = await TestRun.Start("""
            script A lua holds="ReadNotes"
                return 1
            script B lua holds="meep.file.read"
                return 1
            Numbers to=1
            """, run: false);

        await Assert.That(run.Diagnostics).Contains("ReadNotes isn't one of Meep's own permissions, and holds= lists only those");
        await Assert.That(run.Diagnostics).Contains("meep.file.read");
    }

    [Test]
    public async Task The_meep_library_cant_be_changed()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Calc lua'meep.read = function() return "mine" end return 1'
                    Sink as Failed @errors
            """);

        await Assert.That(run.At("Failed").OfType<Meep2.SDK.Messages.ErrorMessage>().Single().Error).Contains("meep can't be changed");
    }
}

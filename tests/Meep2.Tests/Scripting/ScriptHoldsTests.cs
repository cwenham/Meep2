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
        await Assert.That(Denial(run, "InlineRefused").Reasons.Single()).StartsWith("Inline's script holds none of Meep's permissions, so it can't use meep.files.read on");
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

        await Assert.That(Denial(run).Reasons.Single()).Contains("is in the trust store");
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

    [Test]
    public async Task A_script_sees_whether_files_exist_and_lists_folders_it_may_read()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "b.txt"), "b");
        File.WriteAllText(Path.Combine(folder.Path, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(folder.Path, "inner"));

        var run = await TestRun.Start($"""
            script Look lua holds="meep.files.read:{folder.Path}/**"
                return tostring(meep.exists("{folder.Path}/a.txt")) .. "," .. tostring(meep.exists("{folder.Path}/z.txt")) .. ":" .. table.concat(meep.list("{folder.Path}/"), ",")
            Numbers to=1
                Calc Look
                    Sink
                Calc lua'return meep.exists("{folder.Path}/a.txt")' as Inline
                    Sink as Refused @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["true,false:a.txt,b.txt,inner/"]);
        await Assert.That(Denial(run).Needed.Single()).IsEqualTo(PermissionName.Parse("meep.files.read"));
    }

    [Test]
    public async Task A_script_fetches_where_its_holds_and_its_message_allow()
    {
        await using var server = new TestServer(context => context.Request.Url!.AbsolutePath switch
        {
            "/away" => Redirect(context, "http://example.invalid/elsewhere"),
            "/slow" => Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => TestServer.Reply(context, 200, "late")).Unwrap(),
            _ => TestServer.Reply(context, 200, "hello", "text/plain"),
        });
        var port = new Uri(server.Url).Port;

        var run = await TestRun.Start($"""
            script Get lua holds="meep.network.send:127.0.0.1:{port}"
                local body, status = meep.fetch("{server.Url}/hi")
                return body .. " " .. status
            script Private lua holds="meep.network.send:private"
                local body = meep.fetch("{server.Url}/hi")
                return body
            script Away lua holds="meep.network.send:127.0.0.1:{port}"
                return meep.fetch("{server.Url}/away")
            script Public lua holds="meep.network.send:public"
                return meep.fetch("{server.Url}/hi")
            script ByName lua holds="meep.network.send:public"
                return meep.fetch("http://localhost:{port}/hi")
            Numbers to=1
                Calc Get
                    Sink
                Calc Private
                    Sink as Privately
                Calc Away
                    Sink as AwayRefused @errors
                Calc Public
                    Sink as PublicRefused @errors
                Calc ByName
                    Sink as ByNameRefused @errors
                Calc lua'return meep.fetch("{server.Url}/hi")' as Inline
                    Sink as Refused @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["hello 200"]);
        await Assert.That(Texts(run, "Privately")).IsEquivalentTo(["hello"]);
        await Assert.That(Denial(run, "AwayRefused").Reasons.Single()).Contains("doesn't allow meep.network.send on example.invalid:80");
        await Assert.That(Denial(run, "PublicRefused").Reasons.Single()).Contains("holds only meep.network.send:public, which doesn't allow meep.network.send on 127.0.0.1");
        await Assert.That(Denial(run, "ByNameRefused").Reasons.Single()).Contains("may send only to public addresses there");
        await Assert.That(Denial(run).Needed.Single()).IsEqualTo(PermissionName.Parse("meep.network.send"));
    }

    [Test]
    public async Task A_fetch_has_only_the_time_the_script_has_left()
    {
        await using var server = new TestServer(context => Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => TestServer.Reply(context, 200, "late")).Unwrap());

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = await TestRun.Start($"""
            script Slow lua holds="meep.network.send"
                return meep.fetch("{server.Url}/slow")
            Numbers to=1
                Calc Slow
                    Sink as Failed @errors
            """);

        await Assert.That(run.At("Failed").OfType<Meep2.SDK.Messages.ErrorMessage>().Single().Error).Contains("ran for longer than its time limit");
        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(4));
    }

    private static async Task Redirect(System.Net.HttpListenerContext context, string location)
    {
        context.Response.StatusCode = 302;
        context.Response.RedirectLocation = location;
        context.Response.Close();
        await Task.CompletedTask;
    }
}

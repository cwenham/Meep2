using Meep2.Modules;
using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// <c>@trust</c> on a module: what the messages it makes, and everything made from them, are trusted with of what was
/// verified before them, so text from outside can't steer the pipeline's permissions: it can trigger what the pipeline
/// wrote in full, but can't choose a target or pass a gate (lineage-holds.md, Q372).
/// </summary>
public class LineageTrustTests
{
    private static IReadOnlyList<PermissionDenied> Denials(TestRun run, string module) => [.. run.At(module).OfType<PermissionDenied>()];

    private static async Task<string> LoadErrors(string text) => string.Join("\n", (await TestRun.Start(text, run: false)).Diagnostics);

    [Test]
    public async Task Trust_none_stops_messages_choosing_a_target_but_not_triggering_one_written_in_full()
    {
        using var folder = new TemporaryFolder();

        var run = await TestRun.Start($"""
            Numbers to=1 @trust=none
                Save "{folder.Path}/chosen-{"{msg.Value}"}.txt"
                    Sink as Refusals @errors
                Save "{folder.Path}/written.txt"
                    Sink as WrittenErrors @errors
            Numbers to=1
                Save "{folder.Path}/plain-{"{msg.Value}"}.txt"
                    Sink as PlainErrors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "plain-1.txt"))).IsTrue();
        await Assert.That(run.At("PlainErrors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "written.txt"))).IsTrue();
        await Assert.That(run.At("WrittenErrors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "chosen-1.txt"))).IsFalse();
        var reason = Denials(run, "Refusals").Single().Reasons.Single();
        await Assert.That(reason).Contains("This pipeline's own credential");
        await Assert.That(reason).Contains("holds meep.files.write, but Numbers #1 has @trust=none, so what's made from its messages can't choose ");
        await Assert.That(reason).EndsWith("chosen-1.txt for meep.files.write.");
    }

    [Test]
    public async Task Trust_lists_what_messages_may_choose_with_the_narrower_scope()
    {
        using var folder = new TemporaryFolder();
        var input = folder.Write("in-1.txt", "hello");

        var run = await TestRun.Start($"""
            Numbers to=1 @trust="meep.files.write:{folder.Path}/inbox/**"
                Save "{folder.Path}/inbox/{"{msg.Value}"}.txt"
                    Sink as InsideErrors @errors
                Save "{folder.Path}/b-{"{msg.Value}"}.txt"
                    Sink as OutsideErrors @errors
                Fetch "{folder.Path}/in-{"{msg.Value}"}.txt"
                    Sink as ChosenReadErrors @errors
                Fetch "{input}"
                    Sink as Read
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "inbox", "1.txt"))).IsTrue();
        await Assert.That(run.At("InsideErrors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "b-1.txt"))).IsFalse();
        await Assert.That(Denials(run, "OutsideErrors").Single().Reasons.Single())
            .Contains($"but Numbers #1 has @trust=\"meep.files.write:{folder.Path}/inbox/**\", so what's made from its messages can't choose ");
        await Assert.That(Denials(run, "ChosenReadErrors").Single().Reasons.Single()).EndsWith("in-1.txt for meep.files.read.");

        // A file the pipeline names in full is read, whatever the line trusts its messages with.
        await Assert.That(run.At("Read").Single().ToText()).IsEqualTo("hello");
    }

    [Test]
    public async Task A_credential_verified_below_the_narrowing_vouches_again_up_to_what_it_holds()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var lab = await GateLab.CreateAsync("meep.files.read");

        var run = await TestRun.Start($"""
            Read "{lab.File}" @trust=none
                Verify bearer=true
                    Sink as Read @permission=meep.files.read
                    Sink as Written @permission=meep.files.write
                        Sink as WriteErrors @errors
            """, trust: TrustStoreSource.Of(lab.Store()));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Read").Count).IsEqualTo(1);

        // alice's credential doesn't hold meep.files.write, and the pipeline's own no longer counts past the Read.
        await Assert.That(run.At("Written")).IsEmpty();
        await Assert.That(Denials(run, "WriteErrors").Single().Reasons.Single()).Contains("alice's credential doesn't hold meep.files.write.");
    }

    [Test]
    public async Task It_narrows_permissions_people_define_too_not_only_Meeps()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var lab = await GateLab.CreateAsync("ReadNotes", "WriteNotes");

        var run = await TestRun.Start($"""
            Read "{lab.File}"
                Verify bearer=true
                    Derive @trust=none
                        Sink as Narrowed @permission=ReadNotes
                            Sink as NarrowedDenied @errors
                    Derive as Kept @trust=ReadNotes
                        Sink as KeptRead @permission=ReadNotes
                        Sink as KeptWrite @permission=WriteNotes
                            Sink as KeptWriteDenied @errors
            """, trust: TrustStoreSource.Of(lab.Store()));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Narrowed")).IsEmpty();
        await Assert.That(Denials(run, "NarrowedDenied").Single().Reasons.Single())
            .IsEqualTo("alice's credential holds ReadNotes, but Derive #3 has @trust=none, so what's made from its messages doesn't hold ReadNotes.");
        await Assert.That(run.At("KeptRead").Count).IsEqualTo(1);
        await Assert.That(Denials(run, "KeptWriteDenied").Single().Reasons.Single())
            .IsEqualTo("alice's credential holds WriteNotes, but Kept has @trust=ReadNotes, so what's made from its messages doesn't hold WriteNotes.");
    }

    [Test]
    public async Task A_joined_message_is_trusted_with_nothing_one_of_its_lines_was_narrowed_away_from()
    {
        var run = await TestRun.Start("""
            + Numbers to=1 @trust=none
            + Numbers to=1
            Batch 2
                Sink as Joined @permission=meep.files.write
                    Sink as JoinedErrors @errors
            + Numbers to=1
            + Numbers to=1
            Batch 2
                Sink as Clean @permission=meep.files.write
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Clean").Count).IsEqualTo(1);
        await Assert.That(run.At("Joined")).IsEmpty();
        await Assert.That(Denials(run, "JoinedErrors").Single().Reasons.Single()).Contains("but Numbers #1 has @trust=none");
    }

    [Test]
    public async Task A_yes_kept_on_a_message_doesnt_let_a_narrowed_descendant_through()
    {
        // The first gate keeps its yes on the Number and the pipeline's verification; the second, below a narrowing,
        // must not trust it.
        var run = await TestRun.Start("""
            Numbers to=3
                Glance @permission=meep.files.write
                    Derive @trust=none
                        Sink as Second @permission=meep.files.write
                            Sink as SecondDenied @errors
                    Derive as Again
                        Sink as Third @permission=meep.files.write
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Second")).IsEmpty();
        await Assert.That(Denials(run, "SecondDenied").Count).IsEqualTo(3);
        await Assert.That(Denials(run, "SecondDenied").All(d => d.Reasons.Single().Contains("but Derive #3 has @trust=none", StringComparison.Ordinal))).IsTrue();
        await Assert.That(run.At("Third").Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_no_kept_on_a_message_still_counts_below_a_narrowing()
    {
        // The gate on Glance keeps its refusal on the Number; the refusal's error goes on to Derive, whose message's
        // walk reaches the Number below a narrowing and may trust that no.
        var run = await TestRun.Start("""
            #holds none
            Numbers to=1
                Glance @permission=meep.files.write
                    Derive @trust=meep.files.write @errors
                        Sink as Second @permission=meep.files.write
                            Sink as SecondDenied @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Second")).IsEmpty();
        await Assert.That(Denials(run, "SecondDenied").Single().Reasons.Single()).Contains("doesn't hold meep.files.write.");
    }

    [Test]
    public async Task Trust_is_written_as_none_a_name_or_names_in_quotes_and_adds_up()
    {
        using var folder = new TemporaryFolder();

        var run = await TestRun.Start($"""
            Numbers to=1 @trust=meep.files.read @trust="meep.files.write:{folder.Path}/a/** ReadNotes"
                Save "{folder.Path}/a/{"{msg.Value}"}.txt"
                    Sink as Errors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Errors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "a", "1.txt"))).IsTrue();
        var trust = run.Result.Pipeline!.Modules.Single(m => m.Verb == "Numbers").Trust;
        await Assert.That(trust!.Permissions.Select(h => h.ToString())).IsEquivalentTo(["meep.files.read", $"meep.files.write:{folder.Path}/a/**", "ReadNotes"]);
        await Assert.That(run.Result.Pipeline!.Modules.Single(m => m.Verb == "Save").Trust).IsNull();
    }

    [Test]
    public async Task What_a_verb_that_brings_in_text_from_outside_makes_is_trusted_with_nothing_unless_its_line_says_so()
    {
        using var folder = new TemporaryFolder();
        await using var server = new TestServer(context => context.Request.Url!.AbsolutePath == "/page"
            ? TestServer.Reply(context, 200, "hello", "text/plain")
            : TestServer.Reply(context, 404, "", "text/plain"));

        var run = await TestRun.Start($"""
            Numbers to=1
                Fetch "{server.Url}/page"
                    Save "{folder.Path}/default-{"{msg}"}.txt"
                        Sink as DefaultErrors @errors
                    Save "{folder.Path}/written.txt"
                        Sink as WrittenErrors @errors
                Fetch "{server.Url}/page" @trust="meep.files.write:{folder.Path}/listed-hello.txt"
                    Save "{folder.Path}/listed-{"{msg}"}.txt"
                        Sink as ListedErrors @errors
                Fetch "{server.Url}/page" @trust=all
                    Save "{folder.Path}/all-{"{msg}"}.txt"
                        Sink as AllErrors @errors
                Fetch "{server.Url}/page" @trust=none
                    Save "{folder.Path}/none-{"{msg}"}.txt"
                        Sink as NoneErrors @errors
                Fetch "{server.Url}/missing"
                    Sink as ErrorGate @permission=meep.files.write @errors
                    Save "{folder.Path}/errors.log" @errors
                        Sink as LogErrors @errors
                Fetch "{server.Url}/missing" @trust=all
                    Sink as TrustedErrorGate @permission=meep.files.write @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "default-hello.txt"))).IsFalse();
        var reason = Denials(run, "DefaultErrors").Single().Reasons.Single();
        await Assert.That(reason).Contains("holds meep.files.write, but Fetch #2 brings in text from outside, so what's made from its messages can't choose ");
        await Assert.That(reason).EndsWith("default-hello.txt for meep.files.write unless its @trust lists it.");

        // A file the pipeline names in full: the page triggers the write, but didn't choose where it goes.
        await Assert.That(File.Exists(Path.Combine(folder.Path, "written.txt"))).IsTrue();
        await Assert.That(run.At("WrittenErrors")).IsEmpty();

        await Assert.That(run.At("ListedErrors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "listed-hello.txt"))).IsTrue();
        await Assert.That(run.At("AllErrors")).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "all-hello.txt"))).IsTrue();

        // Written on the line, the refusal names it instead.
        await Assert.That(Denials(run, "NoneErrors").Single().Reasons.Single()).Contains("but Fetch #13 has @trust=none, so what's made from its messages can't choose ");

        // Its errors are what it makes too, and may quote the server (Q371): they don't pass a gate, but can be logged
        // to a file the pipeline names in full.
        await Assert.That(run.At("ErrorGate")).IsEmpty();
        await Assert.That(run.At("TrustedErrorGate").Count).IsEqualTo(1);
        await Assert.That(File.Exists(Path.Combine(folder.Path, "errors.log"))).IsTrue();
        await Assert.That(Denials(run, "LogErrors")).IsEmpty();
    }

    [Test]
    public async Task A_message_can_trigger_a_send_to_a_host_written_in_full_but_not_choose_the_host()
    {
        await using var other = new TestServer(context => TestServer.Reply(context, 200, "elsewhere", "text/plain"));
        await using var server = new TestServer(context =>
        {
            var path = context.Request.Url!.AbsolutePath;
            if (path is "/same" or "/away")
            {
                context.Response.StatusCode = 302;
                context.Response.RedirectLocation = path == "/same" ? $"{context.Request.Url.GetLeftPart(UriPartial.Authority)}/page" : $"{other.Url}/page";
                context.Response.Close();
                return Task.CompletedTask;
            }
            return TestServer.Reply(context, 200, $"page {context.Request.Url.Query}", "text/plain");
        });
        var port = new Uri(server.Url).Port;
        var otherPort = new Uri(other.Url).Port;

        var run = await TestRun.Start($"""
            Numbers to=1 @trust=none
                Fetch "{server.Url}/page?n={"{msg.Value}"}"
                    Sink as Query
                Fetch "http://127.0.0.{"{msg.Value}"}:{port}/page"
                    Sink as ChosenHostErrors @errors
                Fetch "{server.Url}/same"
                    Sink as SameHost
                Fetch "{server.Url}/away"
                    Sink as AwayErrors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Query").Single().ToText()).IsEqualTo("page ?n=1");
        await Assert.That(Denials(run, "ChosenHostErrors").Single().Reasons.Single())
            .EndsWith($"but Numbers #1 has @trust=none, so what's made from its messages can't choose 127.0.0.1:{port} for meep.network.send.");

        // A redirect to the same host and port needs nothing more; one elsewhere was chosen by what came back.
        await Assert.That(run.At("SameHost").Single().ToText()).IsEqualTo("page ");
        await Assert.That(Denials(run, "AwayErrors").Single().Reasons.Single()).EndsWith($"can't choose 127.0.0.1:{otherPort} for meep.network.send.");
    }

    [Test]
    public async Task A_script_runs_under_a_narrowing_but_what_it_does_and_makes_stays_narrowed()
    {
        using var folder = new TemporaryFolder();
        var input = folder.Write("in.txt", "hello");

        var run = await TestRun.Start($"""
            Numbers to=1 @trust=none
                Run
                    script = lua:
                        return "ran"
                    Sink as Ran
                    Save "{folder.Path}/script-{"{msg}"}.txt"
                        Sink as SavedErrors @errors
                Run holds="meep.files.read:{folder.Path}/**"
                    script = lua:
                        return meep.read("{input}")
                    Sink as ScriptRead
                    Sink as ScriptReadErrors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();

        // meep.scripts.run isn't narrowed: your script runs.
        await Assert.That(run.At("Ran").Single().ToText()).IsEqualTo("ran");

        // What it returns is made from the narrowed message, so it can't choose a file (Q369).
        await Assert.That(File.Exists(Path.Combine(folder.Path, "script-ran.txt"))).IsFalse();
        await Assert.That(Denials(run, "SavedErrors").Single().Reasons.Single()).EndsWith("script-ran.txt for meep.files.write.");

        // Its calls are narrowed, since their arguments can come from the text.
        await Assert.That(run.At("ScriptRead").Any(m => m.ToText() == "hello")).IsFalse();
        await Assert.That(Denials(run, "ScriptReadErrors").Single().Reasons.Single()).Contains("but Numbers #1 has @trust=none, so what's made from its messages can't choose ");
    }

    [Test]
    public async Task What_a_script_that_may_fetch_returns_is_trusted_with_nothing_unless_its_line_says_so()
    {
        using var folder = new TemporaryFolder();
        await using var server = new TestServer(context => TestServer.Reply(context, 200, "page", "text/plain"));
        var port = new Uri(server.Url).Port;

        var run = await TestRun.Start($"""
            script Get lua holds="meep.network.send:127.0.0.1:{port}"
                local body = meep.fetch("{server.Url}/")
                return body
            Numbers to=1
                Run lua'return "computed"' as Computes
                    Save "{folder.Path}/computed-{"{msg}"}.txt"
                        Sink as ComputedErrors @errors
                Run holds="meep.network.send:127.0.0.1:{port}" as Inline
                    script = lua:
                        local body = meep.fetch("{server.Url}/")
                        return body
                    Save "{folder.Path}/inline-{"{msg}"}.txt"
                        Sink as InlineErrors @errors
                Calc Get as Named
                    Save "{folder.Path}/named-{"{msg}"}.txt"
                        Sink as NamedErrors @errors
                Run Get @trust="meep.files.write:{folder.Path}/**"
                    Save "{folder.Path}/trusted-{"{msg}"}.txt"
                        Sink as TrustedErrors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();

        // A script that can't fetch makes its results from the pipeline's own messages, so they're trusted as those are.
        await Assert.That(File.Exists(Path.Combine(folder.Path, "computed-computed.txt"))).IsTrue();
        await Assert.That(run.At("ComputedErrors")).IsEmpty();

        // One that may fetch may return the page, so it's trusted with nothing by default, written there or named (Q373).
        await Assert.That(File.Exists(Path.Combine(folder.Path, "inline-page.txt"))).IsFalse();
        await Assert.That(Denials(run, "InlineErrors").Single().Reasons.Single()).Contains("but Inline brings in text from outside, so what's made from its messages can't choose ");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "named-page.txt"))).IsFalse();
        await Assert.That(Denials(run, "NamedErrors").Single().Reasons.Single()).EndsWith("named-page.txt for meep.files.write unless its @trust lists it.");

        await Assert.That(File.Exists(Path.Combine(folder.Path, "trusted-page.txt"))).IsTrue();
        await Assert.That(run.At("TrustedErrors")).IsEmpty();

        var modules = run.Result.Pipeline!.Modules;
        await Assert.That(modules.Single(m => m.Name == "Computes").Trust).IsNull();
        await Assert.That(modules.Single(m => m.Name == "Inline").Trust!.Permissions).IsEmpty();
    }

    [Test]
    [Arguments("http://example.com/feed", "https://example.com/feed", true)]
    [Arguments("http://example.com:80/", "https://example.com:443/", true)]
    [Arguments("http://Example.com/", "https://example.com/", true)]
    [Arguments("http://example.com:8080/", "https://example.com/", false)]
    [Arguments("http://example.com/", "https://example.com:8443/", false)]
    [Arguments("http://example.com/", "https://www.example.com/", false)]
    [Arguments("https://example.com/", "https://example.com:8443/", false)]
    [Arguments("http://example.com/", "http://example.com:8080/", false)]
    public async Task An_upgrade_to_https_on_the_same_host_is_the_same_target(string from, string to, bool upgrades)
    {
        await Assert.That(CheckedAddress.Upgrades(new Uri(from), new Uri(to))).IsEqualTo(upgrades);
    }

    [Test]
    [Arguments("/home/alice/notes/today.txt", true)]
    [Arguments("/home/alice/notes/{x}.txt", false)]
    [Arguments("{x}", false)]
    public async Task A_text_is_written_in_full_when_no_message_gave_any_of_it(string written, bool inFull)
    {
        await Assert.That(Pieces(written).WrittenInFull()).IsEqualTo(inFull);
    }

    [Test]
    [Arguments("https://api.example.com/data", true)]
    [Arguments("https://api.example.com/search?q={x}", true)]
    [Arguments("https://api.example.com/{x}", true)]
    [Arguments("https://api.example.com?{x}", true)]
    [Arguments("https://api.example.com#{x}", true)]
    [Arguments("tcp://printer:9100", true)]
    [Arguments("https://{x}.example.com/", false)]
    [Arguments("https://api.example.com{x}", false)]
    [Arguments("http://example.com:80{x}/", false)]
    [Arguments("tcp://printer:{x}", false)]
    [Arguments("http://{x}@example.com/", false)]
    [Arguments("{x}", false)]
    [Arguments("api.example.com/{x}", false)]
    public async Task A_host_is_written_in_full_when_it_ends_before_anything_a_message_gave(string written, bool inFull)
    {
        await Assert.That(Pieces(written).HostWrittenInFull()).IsEqualTo(inFull);
    }

    // Pieces of a text, with {x} standing for a piece the message gave.
    private static IReadOnlyList<TextPiece> Pieces(string written)
    {
        var pieces = new List<TextPiece>();
        var parts = written.Split("{x}");
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
                pieces.Add(new TextPiece("x", FromMessage: true));
            if (parts[i].Length > 0)
                pieces.Add(new TextPiece(parts[i], FromMessage: false));
        }
        return pieces;
    }

    [Test]
    public async Task Trust_reports_its_mistakes_when_the_pipeline_loads()
    {
        await Assert.That(await LoadErrors("Numbers to=1 @trust\n")).Contains("@trust needs the permissions the messages this module makes are trusted with");
        await Assert.That(await LoadErrors("Numbers to=1 @trust=meep.file.read\n")).Contains("Meep has no permission called meep.file.read");
        await Assert.That(await LoadErrors("Numbers to=1 @trust=\"none ReadNotes\"\n")).Contains("@trust=none can't list permissions too");
        await Assert.That(await LoadErrors("Numbers to=1 @trust=42\n")).Contains("@trust needs the permissions");
        await Assert.That(await LoadErrors("Numbers to=1 @trusts=none\n")).Contains("Did you mean 'trust'?");

        // A module that only passes on what it receives makes nothing for @trust to narrow (Q366).
        foreach (var line in new[] { "WriteLine \"x\" @trust=none", "Where msg.Value > 0 @trust=none", "Glance @trust=none" })
            await Assert.That(await LoadErrors($"Numbers to=1\n    {line}\n")).Contains("only passes on the messages it receives, as they are, so it would narrow nothing");

        // One that makes messages of its own, even if it passes some on, takes it.
        await Assert.That(await LoadErrors("Numbers to=1\n    Derive @trust=none\n")).IsEqualTo("");

        // all turns off what a verb that brings in text from outside does by default, so it's written on one of those,
        // and on its own (Q368).
        await Assert.That(await LoadErrors("Numbers to=1 @trust=all\n")).Contains("Numbers's messages are trusted with it already, so it would do nothing");
        await Assert.That(await LoadErrors("Listen \"http://127.0.0.1:1/\" @trust=all @trust=none\n    Send text=\"hi\"\n")).Contains("@trust=all trusts what comes in with everything verified before, so it can't be written with other @trust too.");
        await Assert.That(await LoadErrors("Listen \"http://127.0.0.1:1/\" @trust=\"all meep.files.read\"\n    Send text=\"hi\"\n")).Contains("@trust=all can't list permissions too");
        await Assert.That(await LoadErrors("Listen \"http://127.0.0.1:1/\" @trust=\"all\"\n    Send text=\"hi\"\n")).IsEqualTo("");

        // A script that may fetch brings in text from outside too (Q373); one that can't doesn't.
        await Assert.That(await LoadErrors("Numbers to=1\n    Run lua'return 1' @trust=all\n")).Contains("Run's messages are trusted with it already, so it would do nothing");
        await Assert.That(await LoadErrors("Numbers to=1\n    Run holds=\"meep.network.send\" @trust=all\n        script = lua:\n            return meep.fetch(\"http://127.0.0.1:1/\")\n")).IsEqualTo("");
    }
}

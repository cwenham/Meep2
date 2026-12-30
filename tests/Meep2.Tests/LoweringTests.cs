using Meep2.Codec;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;
using static Meep2.SDK.Messages.Sensitivity;
using Numbers = Meep2.Tests.Support.Numbers;

namespace Meep2.Tests;

/// <summary>
/// Saying that what a line makes is less sensitive than what it's made from (sensitivity.md, Q842 to Q844): <c>@lower</c>,
/// what may be read above it, and <c>@expose</c>.
/// </summary>
public class LoweringTests
{
    private const string Secret = "swordfish";

    // A secret, a message made from it that a line says is benign, and a line under that, whose results are at Out and
    // whose errors are at Errors.
    private static string Below(string line, string level = "compromising", string lower = "benign") => $"""
        Prose "{Secret}" @sensitivity={level} as Original
            Render meep'clean' @lower={lower} as Clean
                {line}
                    Sink as Out @no-errors
                    Sink as Errors @errors
        """;

    private static string Says(TestRun run) =>
        $"{run.Diagnostics}\n{string.Join("\n", run.Received.Select(r => $"{r.Module}: {r.Message.ToText()}"))}\n{string.Join("\n", run.Notices)}";

    [Test]
    public async Task What_a_line_makes_is_no_more_sensitive_than_it_says_but_its_errors_are()
    {
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" @sensitivity=compromising
                Render meep'clean' @lower=benign
                    Sink as Benign
                    WriteLine "made from it"
                        Sink as Made
                Render meep'clean' @lower=delicate
                    Sink as Delicate
                Render meep'{fam.Nobody.Text}' @lower=benign
                    Sink as Failed @errors
            Prose "x"
                Render meep'clean' @lower=delicate
                    Sink as Unmarked
            Prose "x" as Nobody
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Benign").Single().Sensitivity).IsEqualTo(Benign);
        await Assert.That(run.At("Made").Single().Sensitivity).IsEqualTo(Benign);
        await Assert.That(run.At("Delicate").Single().Sensitivity).IsEqualTo(Delicate);
        await Assert.That(run.At("Failed").Single()).IsAssignableTo<ErrorMessage>();
        await Assert.That(run.At("Failed").Single().Sensitivity).IsEqualTo(Compromising);
        // It says at most how sensitive, so what's less so already stays as it was.
        await Assert.That(run.At("Unmarked").Single().Sensitivity).IsEqualTo(Unmarked);
        await Assert.That(run.Notices).IsEmpty();
    }

    [Test]
    [Arguments("", "compromising", Benign)]
    [Arguments("", "classified", Benign)]
    [Arguments("", "grave", Grave)]
    [Arguments("#holds meep.sensitivity.lower:compromising", "compromising", Benign)]
    [Arguments("#holds meep.sensitivity.lower:compromising", "delicate", Benign)]
    [Arguments("#holds meep.sensitivity.lower:delicate", "compromising", Compromising)]
    [Arguments("#holds none", "delicate", Delicate)]
    public async Task A_message_is_lowered_only_from_a_level_the_pipeline_may_lower_from(string holds, string level, Sensitivity expected)
    {
        var run = await TestRun.Start($"""
            {holds}
            Prose "{Secret}" times=3 @sensitivity={level}
                Render meep'clean' @lower=benign
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink").Select(m => m.Sensitivity)).IsEquivalentTo([expected, expected, expected]);
        if (expected == Benign)
        {
            await Assert.That(run.Notices).IsEmpty();
        }
        else
        {
            // It says so once, not for every message.
            await Assert.That(run.Notices.Count).IsEqualTo(1);
            await Assert.That(run.Notices.Single()).Contains($"makes messages that stay {level}, though its line says @lower=benign: ");
        }
    }

    [Test]
    public async Task A_message_that_holds_others_stays_as_sensitive_as_they_are()
    {
        var made = new Collect<Message>();
        var notices = new List<string>();
        var builder = new PipelineBuilder(options: new PipelineOptions { Notice = notices.Add, Credential = PipelineCredential.Owner("a test built it") });
        var source = builder.AddSource(() => new Numbers(1, 2), options: new NodeOptions { Sensitivity = Compromising });
        var middle = builder.Add(() => new Map<Number>((number, context) => context.Emit(number.Value == 1 ? new Zipped(number, number) : new Word("two"))),
            options: new NodeOptions { Lower = Benign });
        builder.Connect(source, middle);
        builder.Connect(middle, builder.Add(() => made));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        await Assert.That(made.Received.Select(m => m.Sensitivity)).IsEquivalentTo([Compromising, Benign]);
        await Assert.That(notices.Single()).Contains("a Zipped holds the messages it's made from");
        await Assert.That(HeldMessages.In(typeof(Batched))).IsTrue();
        await Assert.That(HeldMessages.In(typeof(Word))).IsFalse();
        await Assert.That(HeldMessages.In(typeof(JsonMessage))).IsFalse();
    }

    [Test]
    [Arguments("Numbers to=1 @lower", "@lower needs the level of what the module makes")]
    [Arguments("Numbers to=1 @lower=unmarked", "If nothing in it is sensitive, say benign.")]
    [Arguments("Numbers to=1 @lower=grave", "@lower=grave would do nothing")]
    [Arguments("Numbers to=1 @lower=classified", "@lower=classified would do nothing")]
    [Arguments("Numbers to=1 @lower=bening", "Did you mean 'benign'?")]
    [Arguments("Numbers to=1 @lower=benign @sensitivity=delicate", "use one or the other")]
    [Arguments("Numbers to=1\n    Where msg.Value > 0 @lower=benign", "Where passes on the messages it receives with everything in them")]
    [Arguments("Numbers to=1\n    Mark classified @lower=benign", "Mark passes on the messages it receives with everything in them")]
    [Arguments("Numbers to=1\n    Batch 2 @lower=benign", "What Batch makes holds the messages it's made from")]
    [Arguments("Numbers to=1 as N\n    Sink @expose", "@expose needs the members of earlier messages")]
    [Arguments("Numbers to=1 as N\n    Sink @expose=\"\"", "@expose needs the members of earlier messages")]
    [Arguments("Numbers to=1 as N\n    Sink @expose=\"msg.Value\"", "msg.Value isn't a member of an earlier message")]
    [Arguments("Numbers to=1 as N\n    Sink @expose=\"fam.N\"", "would expose everything in N's messages")]
    [Arguments("Numbers to=1 as Count\n    Sink @expose=\"fam.Cuont.Value\"", "Did you mean 'Count'?")]
    [Arguments("Numbers to=1 as N\n    Sink @expose=\"fam.N.Vlaue\"", "Did you mean 'Value'?")]
    [Arguments("#holds meep.sensitivity.lower:grave\nNumbers to=1", "nothing lowers them")]
    public async Task Lowering_that_makes_no_sense_is_an_error_as_it_loads(string text, string expected)
    {
        var run = await TestRun.Start(text, run: false);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    [Arguments("Render meep'{fam.Original.Text}'")]
    [Arguments("Render meep'{fam.Original}'")]
    [Arguments("Render meep'{fam?.Original?.Text}'")]
    [Arguments("Render meep'{msg.Parent}'")]
    [Arguments("Render meep'{msg.Parent?.ToText()}'")]
    [Arguments("Render meep'{msg.Parents[0]}'")]
    [Arguments("Render meep'{msg.Parents.First}'")]
    [Arguments("Render meep'{msg.Fam[\"Original\"]}'")]
    [Arguments("Render meep'{msg.Fam.Nearest(\"Original\")}'")]
    [Arguments("Render meep'{msg.Fam.All(\"Original\")[0]}'")]
    [Arguments("Where fam.Original.Text.Length == 9")]
    [Arguments("Render liquid'{{ fam.Original.Text }}'")]
    [Arguments("Render liquid'{{ fam.Original }}'")]
    [Arguments("Render liquid'{{ fam.Original | json }}'")]
    [Arguments("Render liquid'{{ msg.Parent.Text }}'")]
    [Arguments("Render liquid'{{ msg.Parents[0].Text }}'")]
    [Arguments("Render liquid'{{ msg.Parents | first }}'")]
    [Arguments("Render liquid'{{ msg.Parents | json }}'")]
    [Arguments("Render liquid'{{ msg.Parents | map: \"Text\" }}'")]
    [Arguments("Render liquid'{% for p in msg.Parents %}{{ p.Text }}{% endfor %}'")]
    [Arguments("Render liquid'{% for pair in msg.Parent %}{{ pair[1] }}{% endfor %}'")]
    [Arguments("Run lua'return msg.Parent.Text'")]
    [Arguments("Run lua'return { text = msg.Parents[1].Text }'")]
    [Arguments("Run lua'return tostring(msg.Parent)'")]
    [Arguments("Run lua'return #msg.Parent'")]
    [Arguments("Run lua'return msg.Parent'")]
    [Arguments("Run lua'for k, v in pairs(msg.Parent) do return v end'")]
    public async Task Below_a_lowered_message_nothing_more_sensitive_can_be_read(string line)
    {
        var run = await TestRun.Start(Below(line));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Out")).IsEmpty().Because(Says(run));
        await Assert.That(run.At("Errors").Count).IsEqualTo(1);
        var error = run.At("Errors").Single().ToText();
        await Assert.That(error).Contains("is compromising and this message is benign, so what's made from it here would be marked too low.");
        await Assert.That(Says(run) + run.Output).DoesNotContain(Secret);
    }

    [Test]
    [Arguments("Render meep'{fam.Clean.Text}, {msg.Parents.Count}'", "clean, 1")]
    [Arguments("Render liquid'{% if fam.Original %}made from it{% endif %}'", "made from it")]
    [Arguments("Render liquid'{% if msg.Parent %}has a parent{% endif %}'", "has a parent")]
    [Arguments("Render liquid'{{ fam.Clean.Text }}'", "clean")]
    [Arguments("Run lua'if msg.Parent then return \"has a parent\" end'", "has a parent")]
    [Arguments("Run lua'local n = 0 for k in pairs(msg) do n = n + 1 end return n > 3 and msg.Text'", "clean again")]
    public async Task Below_a_lowered_message_whats_no_more_sensitive_can_be_read_and_that_theres_more(string line, string expected)
    {
        // A message further down still, so there's one above it that's as sensitive as it is.
        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" @sensitivity=compromising as Original
                Render meep'clean' @lower=benign as Clean
                    Render meep'clean again'
                        {{line}}
                            Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink").Single().ToText()).IsEqualTo(expected).Because(Says(run));
        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Benign);
    }

    [Test]
    public async Task Books_can_be_looked_up_below_a_lowered_message()
    {
        var run = await TestRun.Start(Below("Render meep'{library[\"Countries\"][0]} {library[\"Fibonacci\"][msg.Text.Length].Value}'"));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Out").Single().ToText()).IsEqualTo("Afghanistan 5").Because(Says(run));
    }

    [Test]
    public async Task Whats_as_sensitive_as_the_message_can_be_read_as_ever()
    {
        var run = await TestRun.Start("""
            Prose "one" @sensitivity=compromising as Original
                Render meep'two' as Next
                    Render meep'{fam.Original.Text} {msg.Parent}'
                        Sink as Holes
                    Render liquid'{{ fam.Original.Text }} {{ msg.Parents[0].Text }}'
                        Sink as Liquid
                    Run lua'return msg.Parent.Text'
                        Sink as Lua
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Holes").Single().ToText()).IsEqualTo("one one");
        await Assert.That(run.At("Liquid").Single().ToText()).IsEqualTo("one one");
        await Assert.That(run.At("Lua").Single().ToText()).IsEqualTo("one");
    }

    [Test]
    public async Task A_message_written_as_JSON_in_a_template_leaves_out_its_family()
    {
        var run = await TestRun.Start(Below("Render liquid'{{ msg | json }}{{ msg.EmittedBy.Name }}'"));

        await Assert.That(run.Diagnostics).IsEmpty();
        var text = run.At("Out").Single().ToText();
        await Assert.That(text).StartsWith("{\"Text\":\"clean\"");
        await Assert.That(text).EndsWith("}Clean");
        await Assert.That(text).DoesNotContain(Secret);
        await Assert.That(text).DoesNotContain("Parent");
        await Assert.That(text).DoesNotContain("Holder"); // the pipeline's owner, in the credential every message comes from
    }

    private static readonly string s_transcript = ProseSource.Hold(
        """{"project": {"name": "Meep", "path": "/home/me"}, "files": ["a.md", "b.md"], "text": "swordfish"}""");

    // The same, with a transcript of JSON.
    private static string BelowTranscript(string line, string level = "compromising", string holds = "") => $"""
        {holds}
        Prose "{s_transcript}" @sensitivity={level}
            Extract "$" as Transcript
                Render meep'clean' @lower=benign
                    {line}
                        Sink as Out @no-errors
                        Sink as Errors @errors
        """;

    [Test]
    [Arguments("Render meep'{fam.Transcript.project.name}' @expose=\"fam.Transcript.project\"", "Meep")]
    [Arguments("Render meep'{fam.Transcript.project.name}' @expose=\"fam.Transcript.project.name\"", "Meep")]
    [Arguments("Render meep'{fam?.Transcript?.project?.name}' @expose=\"fam.Transcript.project.name\"", "Meep")]
    [Arguments("Render meep'{fam.Transcript.project.name.Length}' @expose=\"fam.Transcript.project\"", "4")]
    [Arguments("Render meep'{fam.Transcript.files[1]}' @expose=\"fam.Transcript.project fam.Transcript.files\"", "b.md")]
    [Arguments("Render meep'{fam.Transcript.files[1]}' @expose=\"fam.Transcript.project\" @expose=\"fam.Transcript.files\"", "b.md")]
    [Arguments("Render liquid'{{ fam.Transcript.project.name }}' @expose=\"fam.Transcript.project\"", "Meep")]
    [Arguments("Render liquid'{{ fam.Transcript.project.name }}' @expose=\"fam.Transcript.project.name\"", "Meep")]
    [Arguments("Render liquid'{% for f in fam.Transcript.files %}{{ f }} {% endfor %}' @expose=\"fam.Transcript.files\"", "a.md b.md ")]
    public async Task A_line_can_read_what_it_exposes(string line, string expected)
    {
        var run = await TestRun.Start(BelowTranscript(line));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Out").Count).IsEqualTo(1).Because(Says(run));
        await Assert.That(run.At("Out").Single().ToText()).IsEqualTo(expected);
        await Assert.That(run.At("Out").Single().Sensitivity).IsEqualTo(Benign);
    }

    [Test]
    [Arguments("Render meep'{fam.Transcript.text}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render meep'{fam.Transcript}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render meep'{fam.Transcript.project}' @expose=\"fam.Transcript.project.name\"")]
    [Arguments("Render meep'{fam.Transcript.project.path}' @expose=\"fam.Transcript.project.name\"")]
    [Arguments("Render meep'{fam.Prose.Text}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render meep'{fam.Transcript.Parent}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render meep'{msg.Parent}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render liquid'{{ fam.Transcript.text }}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render liquid'{{ fam.Transcript }}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render liquid'{{ fam.Transcript.project }}' @expose=\"fam.Transcript.project.name\"")]
    [Arguments("Render liquid'{{ fam.Transcript.project.path }}' @expose=\"fam.Transcript.project.name\"")]
    [Arguments("Render liquid'{{ fam.Transcript.Parent.Text }}' @expose=\"fam.Transcript.project\"")]
    [Arguments("Render liquid'{{ msg.Parent.text }}' @expose=\"fam.Transcript.project\"")]
    public async Task A_line_cant_read_what_it_doesnt_expose(string line)
    {
        var run = await TestRun.Start(BelowTranscript(line));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Out")).IsEmpty().Because(Says(run));
        await Assert.That(run.At("Errors").Single().ToText()).Contains("would be marked too low");
        await Assert.That(Says(run)).DoesNotContain(Secret);
        await Assert.That(Says(run)).DoesNotContain("/home/me");
    }

    [Test]
    public async Task Exposing_needs_the_permission_to_lower_and_never_exposes_whats_grave()
    {
        // What a pipeline with this credential says to a line that exposes something of a message at this level.
        static string? Refused(Sensitivity level, PipelineCredential? credential)
        {
            var exposures = new Exposures([["Transcript", "project"]]);
            if (credential is not null)
            {
                var builder = new PipelineBuilder(options: new PipelineOptions { Credential = credential });
                builder.AddSource(() => new Numbers(1), options: new NodeOptions { Exposed = exposures });
                builder.Build();
            }
            try
            {
                exposures.Demand(new Word("low") { Sensitivity = Benign }, new Word("high") { Sensitivity = level }, "fam.Transcript");
                return null;
            }
            catch (EvaluationException exception)
            {
                return exception.Message;
            }
        }

        var owner = PipelineCredential.Owner("a test built it");
        await Assert.That(Refused(Classified, owner)).IsNull();
        await Assert.That(Refused(Grave, owner)).Contains("Nothing exposes a grave message");
        await Assert.That(Refused(Compromising, PipelineCredential.None("it came from a stranger"))).StartsWith("fam.Transcript is compromising, and @expose can't use any of it here: ");
        // Until a pipeline says so, nothing may.
        await Assert.That(Refused(Compromising, null)).Contains("nothing says it holds meep.sensitivity.lower");
        await Assert.That(Refused(Benign, null)).IsNull();
    }

    [Test]
    public async Task Changing_what_a_running_line_exposes_changes_what_it_reads()
    {
        static string Text(string expose) => $$"""
            Interval 1h @sensitivity=compromising as Original
                Render meep'clean' @lower=benign
                    Render meep'{fam.Original.Count}' {{expose}}
                        Sink as Out @no-errors
                        Sink as Errors @errors
            """;
        var time = new FakeTime();
        await using var live = TestRun.BeginLive(Text("@expose=\"fam.Original.Count\""), time);
        async Task Tick(string at)
        {
            await live.Quiet();
            var before = live.Run.At(at).Count;
            time.Advance(TimeSpan.FromHours(1));
            await Wait.Until(() => live.Run.At(at).Count > before);
        }

        await Tick("Out");
        await Assert.That(live.Run.At("Errors")).IsEmpty();
        await Assert.That((await live.Pipeline.ChangeAsync(Text(""))).Applied).IsTrue();
        await Tick("Errors");
        await Assert.That((await live.Pipeline.ChangeAsync(Text("@expose=\"fam.Original.Count\""))).Applied).IsTrue();
        await Tick("Out");
        await Assert.That(live.Run.At("Errors").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Whats_written_below_a_lowered_message_leaves_out_what_was_more_sensitive()
    {
        static Message Lowered()
        {
            var plain = Recordings.Emitted(new Word("plain"), Recordings.Module(1, "Plain"));
            var original = Recordings.Emitted(new Word(Secret) { Sensitivity = Compromising }, Recordings.Module(2, "Original"), plain);
            return Recordings.Emitted(new Word("clean") { Sensitivity = Unmarked }, Recordings.Module(3, "Clean"), original);
        }

        var named = new HashSet<string> { ModuleContext.AnyFamName };
        foreach (var options in new[] { new WriteOptions { Family = FamilyRule.Full }, new WriteOptions { FamNames = named } })
        {
            var bytes = Recordings.Write([Lowered()], options);
            var read = Recordings.Read(bytes).Single().Message;

            await Assert.That(read.Parent).IsTypeOf<MessageStub>();
            await Assert.That(read.Parent!.Sensitivity).IsEqualTo(Compromising);
            await Assert.That(((Word)read.Parent!.Parent!).Value).IsEqualTo("plain");
        }

        // A pipeline's own saved state keeps it, for its @expose to read after a restart.
        var saved = Recordings.RoundTrip([Lowered()], new WriteOptions { FamNames = named, MoreSensitiveAncestors = true }).Single().Message;
        await Assert.That(((Word)saved.Parent!).Value).IsEqualTo(Secret);

        // It's what each message says that counts, so one as sensitive keeps what a lowered one before it left out.
        var original = Recordings.Emitted(new Word(Secret) { Sensitivity = Compromising }, Recordings.Module(2, "Original"));
        var both = Recordings.RoundTrip(
            [
                Recordings.Emitted(new Word("clean"), Recordings.Module(3, "Clean"), original),
                Recordings.Emitted(new Word("not") { Sensitivity = Compromising }, Recordings.Module(4, "Not"), original),
            ],
            new WriteOptions { Family = FamilyRule.Full });
        await Assert.That(both[1].Message.Parent).IsTypeOf<Word>();
    }

    [Test]
    public async Task A_recording_made_below_a_lowered_message_doesnt_hold_the_original()
    {
        using var folder = new TemporaryFolder();
        var file = Path.Combine(folder.Path, "clean.meeprec");
        var run = await TestRun.Start($"""
            Prose "{Secret}" @sensitivity=compromising as Original
                Render meep'clean' @lower=benign
                    Record "{file}" family=full
                Render meep'not clean'
                    Record "{file}.whole" family=full
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        var clean = Recordings.Read(await File.ReadAllBytesAsync(file)).Single().Message;
        var whole = Recordings.Read(await File.ReadAllBytesAsync(file + ".whole")).Single().Message;
        await Assert.That(clean.Sensitivity).IsEqualTo(Benign);
        await Assert.That(clean.Parent).IsTypeOf<MessageStub>();
        await Assert.That(whole.Parent!.ToText()).IsEqualTo(Secret);
    }

    [Test]
    public async Task Modifiers_in_an_included_file_are_read_from_it()
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "lib.meep"), """
            // Longer than the file that includes it, so a line read from the wrong one isn't there.



            template Marked
                Render meep'x' @sensitivity=compromising
                    Render meep'y' @lower=delicate @permission=meep.files.read
            """);
        var path = Path.Combine(folder.Path, "main.meep");
        var run = await TestRun.Start("""
            #include "lib.meep"
            Numbers to=1
                Marked
                    Sink
            """, path: path);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Delicate);
    }
}

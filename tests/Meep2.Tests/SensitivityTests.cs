using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Meep2.Cli;
using Meep2.Codec;
using Meep2.Meeplang.Loading;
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
/// How bad a leak of a message would be (sensitivity.md): the level every message has, and that what's made from one is
/// at least as sensitive, however it's made.
/// </summary>
public class SensitivityTests
{
    // Runs numbers through a module at a level, and returns everything it emitted.
    private static async Task<IReadOnlyList<Message>> Made(Sensitivity level, Func<AInflection> module, params int[] values)
    {
        var made = new Collect<Message>();
        var builder = new PipelineBuilder(options: new PipelineOptions { UnhandledError = _ => { } });
        var source = builder.AddSource(() => new Numbers(values.Length == 0 ? [1] : values), options: new NodeOptions { Sensitivity = level });
        var middle = builder.Add(module);
        builder.Connect(source, middle);
        builder.Connect(middle, builder.Add(() => made));
        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        return made.Received;
    }

    private static Func<AInflection> Doing(Action<Number, ModuleContext> handle) => () => new Map<Number>(handle);

    [Test]
    public async Task Levels_are_in_order_and_combine_by_the_highest()
    {
        await Assert.That(Enum.GetValues<Sensitivity>().Order()).IsEquivalentTo([Benign, Unmarked, Delicate, Compromising, Classified, Grave]);
        await Assert.That(new Number(1).Sensitivity).IsEqualTo(Unmarked);
        await Assert.That(SensitivityLevels.Highest(Benign, Unmarked)).IsEqualTo(Unmarked);
        await Assert.That(SensitivityLevels.Said(Benign, Unmarked)).IsEqualTo(Benign);
        await Assert.That(SensitivityLevels.Said(Unmarked, Benign)).IsEqualTo(Benign);
        await Assert.That(SensitivityLevels.Said(Delicate, Benign)).IsEqualTo(Delicate);
    }

    [Test]
    public async Task What_is_made_from_a_message_is_at_least_as_sensitive_however_its_made()
    {
        var problems = new List<string>();
        async Task Check(string how, Func<AInflection> module, Sensitivity expected = Compromising)
        {
            var made = await Made(Compromising, module);
            if (made.Count == 0)
                problems.Add($"{how}: nothing was made");
            problems.AddRange(made.Where(m => m.Sensitivity != expected).Select(m => $"{how}: {m.GetType().Name} is {m.Sensitivity}"));
        }

        await Check("passed on", Doing((n, c) => c.Emit(n)));
        await Check("a new message", Doing((n, c) => c.Emit(new Number(2))));
        await Check("a copy", Doing((n, c) => c.Emit(n with { Value = 2 })));
        await Check("its parent named", Doing((n, c) => c.Emit(new Number(2) { Parents = [n] })));
        await Check("through a copy never emitted", Doing((n, c) => c.Emit(new Number(3) { Parents = [n with { Value = 2 }] })));
        await Check("tracked", Doing((n, c) => _ = c.EmitTracked(new Number(2))));
        await Check("an error", Doing((n, c) => c.EmitError("no good")));
        await Check("an exception", Doing((n, c) => throw new InvalidOperationException("boom")));
        await Check("said to be less", Doing((n, c) => c.Emit(new Number(2) { Sensitivity = Benign })));
        await Check("a copy said to be less", Doing((n, c) => c.Emit(n with { Sensitivity = Benign })));
        await Check("said to be more", Doing((n, c) => c.Emit(new Number(2) { Sensitivity = Classified })), Classified);
        await Check("as it's flushed", () => new LastWord());

        await Assert.That(string.Join("\n", problems)).IsEqualTo("");
    }

    [Test]
    public async Task What_is_made_from_several_messages_is_as_sensitive_as_the_most_sensitive()
    {
        var run = await TestRun.Start("""
            + Numbers to=1 @sensitivity=delicate
            + Say "a" @sensitivity=classified
            Zip
                Sink
            Numbers to=3
                Mark compromising where msg.Value == 2
                    Batch 3
                        Sink as Batches
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.At("Batches").Single().Sensitivity).IsEqualTo(Compromising);
    }

    [Test]
    public async Task A_message_already_sent_keeps_its_level_when_one_made_from_it_has_a_higher()
    {
        var run = await TestRun.Start("""
            Numbers to=1 as Src
                Mark classified
                    Sink as Marked
                Sink as Plain
            """);

        await Assert.That(run.At("Marked").Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.At("Marked").Single().Parent).IsSameReferenceAs(run.At("Plain").Single());
        await Assert.That(run.At("Plain").Single().Sensitivity).IsEqualTo(Unmarked);
    }

    [Test]
    public async Task What_comes_from_a_benign_tick_is_benign_only_where_nothing_is_added()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("timetable.txt", "7:15 to town");

        var run = await TestRun.Start($$$"""
            Interval 1ms count=1 as Src
                Sink as Ticks
                Render liquid'{{ msg.Count }}'
                    Sink as Rendered
                Fetch "{{{file}}}"
                    Sink as Files
                Fetch "{{{file}}}" @sensitivity=benign
                    Extract regex='\d+'
                        Sink as Times
                Enumerate "Fetched Names"
                    Sink as Fetched
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Ticks").Single().Sensitivity).IsEqualTo(Benign);
        await Assert.That(run.At("Rendered").Single().Sensitivity).IsEqualTo(Benign);
        await Assert.That(run.At("Files").Single().Sensitivity).IsEqualTo(Unmarked).Because("nobody has said what's in the file");
        await Assert.That(run.At("Times").Select(m => m.Sensitivity).Distinct()).IsEquivalentTo([Benign]);
        await Assert.That(run.At("Fetched").Select(m => m.Sensitivity).Distinct()).IsEquivalentTo([Unmarked]).Because("a book from outside can't promise it's benign");
    }

    [Test]
    public async Task A_verb_says_how_sensitive_what_it_makes_is_and_its_line_can_only_raise_it()
    {
        var made = new Collect<Message>();
        var builder = new PipelineBuilder();
        foreach (var line in (Sensitivity[])[Unmarked, Benign, Grave])
            builder.Connect(builder.AddSource(() => new Mailbox(), options: new NodeOptions { Sensitivity = line }), builder.Add(() => made));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        await Assert.That(made.Received.Select(m => m.Sensitivity).Order()).IsEquivalentTo([Compromising, Compromising, Grave]);
    }

    [Test]
    public async Task A_modules_own_fault_is_as_sensitive_as_the_most_sensitive_message_it_has_taken()
    {
        var unhandled = new ConcurrentQueue<ErrorMessage>();
        var builder = new PipelineBuilder(options: new PipelineOptions { UnhandledError = unhandled.Enqueue });
        builder.Connect(
            builder.AddSource(() => new Messages(new Number(1) { Sensitivity = Classified }, new Number(2))),
            builder.Add(() => new FailsAtTheEnd()));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        await Assert.That(unhandled.Single().Sensitivity).IsEqualTo(Classified);
    }

    [Test]
    public async Task Levels_compare_by_name_in_expressions()
    {
        var run = await TestRun.Start("""
            Numbers to=4
                Mark classified where msg.Value == 4
                    Mark delicate where msg.Value >= 3
                        Where msg.Sensitivity >= compromising
                            Sink as High
                        Where msg.Sensitivity == delicate
                            Sink as Low
                        Where msg.Sensitivity < delicate
                            Sink as Rest
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("High").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([4]);
        await Assert.That(run.At("Low").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([3]);
        await Assert.That(run.At("Rest").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task Mark_passes_on_what_its_condition_is_false_for_or_doesnt_fit_and_whats_as_sensitive_already()
    {
        var run = await TestRun.Start("""
            Shapes
                Mark compromising where msg.Side > 1
                    Sink as Shapes
            Numbers to=1 @sensitivity=grave as Src
                Mark delicate
                    Sink as Graves
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Shapes").Select(m => $"{m.GetType().Name} {m.Sensitivity}")).IsEquivalentTo(["Square Compromising", "Circle Unmarked"]);
        await Assert.That(run.At("Graves").Single().Sensitivity).IsEqualTo(Grave);
        await Assert.That(run.At("Graves").Single().EmittedBy!.Verb).IsEqualTo("Numbers").Because("one that needs no marking isn't copied");
    }

    [Test]
    public async Task A_message_whose_condition_cant_be_worked_out_doesnt_go_on_unmarked()
    {
        var run = await TestRun.Start("""
            Prose "[]"
                Extract "$"
                    Mark compromising where msg.secret.deep == 1
                        Sink as Marked @no-errors
                        Sink as Errors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Marked")).IsEmpty();
        await Assert.That(run.At("Errors").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Numbers to=1 @sensitivity", "@sensitivity needs a level")]
    [Arguments("Numbers to=1 @sensitivity=unmarked", "@sensitivity=unmarked says nothing")]
    [Arguments("Numbers to=1 @sensitivity=secret", "secret isn't a level. The levels are benign, unmarked, delicate, compromising, classified, grave.")]
    [Arguments("Numbers to=1 @sensitivity=\"compromising/finance\"", "a level's name has no / in it")]
    [Arguments("Numbers to=1 @sensitivity=clasified", "Did you mean 'classified'?")]
    [Arguments("Numbers to=1\n    Where msg.Value > 0 @sensitivity=delicate", "Where only passes on the messages it receives")]
    [Arguments("Numbers to=1\n    Mark unmarked", "Mark unmarked would do nothing")]
    [Arguments("Numbers to=1\n    Mark benign", "Mark benign would do nothing")]
    [Arguments("Numbers to=1\n    Mark 2", "2 isn't a level")]
    public async Task A_level_that_makes_no_sense_is_an_error_as_it_loads(string text, string expected)
    {
        var run = await TestRun.Start(text, run: false);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    [Arguments("compromising")]
    [Arguments("Compromising")]
    [Arguments("\"compromising\"")]
    public async Task A_level_is_written_bare_or_in_quotes_in_any_case(string level)
    {
        var run = await TestRun.Start($"""
            Numbers to=1 @sensitivity={level}
                Sink as Line
            Numbers to=1
                Mark {level}
                    Sink as Marked
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Line").Single().Sensitivity).IsEqualTo(Compromising);
        await Assert.That(run.At("Marked").Single().Sensitivity).IsEqualTo(Compromising);
    }

    [Test]
    public async Task A_level_is_written_and_read_with_each_message_and_its_ancestors_stubs_included()
    {
        var levels = Enum.GetValues<Sensitivity>();
        var messages = levels.Select(level => (Message)Recordings.Emitted(
            new Number((int)level) { Sensitivity = level },
            Recordings.Module(2, "Make"),
            Recordings.Emitted(new Word("parent") { Sensitivity = level }, Recordings.Module(1, "Say")))).ToList();

        var read = Recordings.RoundTrip(messages).Select(r => r.Message).ToList();

        await Assert.That(read.Select(m => m.Sensitivity)).IsEquivalentTo(levels);
        await Assert.That(read.Select(m => m.Parent!.Sensitivity)).IsEquivalentTo(levels);
        await Assert.That(read.All(m => m.Parent is MessageStub)).IsTrue();
    }

    [Test]
    public async Task A_recording_from_before_there_were_levels_is_read_as_unmarked()
    {
        using var stream = typeof(SensitivityTests).Assembly.GetManifestResourceStream("Fixtures.Recordings.layout-1.meeprec")!;
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);

        var read = Recordings.Read(bytes.ToArray()).Select(r => r.Message).ToList();

        await Assert.That(read.Select(m => m.ToText())).IsEquivalentTo(["text 1", "text 2"]);
        await Assert.That(read.Select(m => m.Sensitivity).Distinct()).IsEquivalentTo([Unmarked]);
    }

    [Test]
    public async Task A_message_saved_with_a_modules_state_keeps_its_level_over_a_restart()
    {
        using var folder = new TemporaryFolder();
        var state = new StateSettings { Folder = Path.Combine(folder.Path, "p"), Sync = false, Flush = TimeSpan.FromDays(1), ClockSynchronised = () => true };
        var time = new FakeTime();
        const string Text = """
            Interval 1d
                Where false
                    Expect by msg.Payload every=15m
                        Sink
            """;
        await using (var first = TestRun.Begin(Text, time: time, state: state))
        {
            await first.Quiet();
            var expect = first.Pipeline.Modules.Single(m => m.Verb == "Expect");
            first.Pipeline.Inject(expect, new Tick(1) { Payload = "bed-1", Sensitivity = Compromising });
            await Wait.Until(() => first.Pipeline.GetStats(expect).Handled >= 1);
        }
        time.Advance(TimeSpan.FromMinutes(20));

        await using var second = TestRun.Begin(Text, time: time, state: state);
        await Wait.Until(() => time.TimerCount >= 3); // the store's, the Interval's, and Expect's, overdue
        time.Advance(TimeSpan.FromSeconds(1)); // the fake clock fires even an overdue timer only as it moves
        await Wait.Until(() => second.Run.At("Sink").OfType<Missing>().Any());

        await Assert.That(second.Run.At("Sink").OfType<Missing>().Single().Sensitivity).IsEqualTo(Compromising);
    }

    // What a pipeline whose module throws quoting each message writes in its log.
    private static async Task<string> LogOf(string source, PipelineOptions? options = null, string defaults = "")
    {
        var log = new ConcurrentQueue<string>();
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).Add(typeof(ProseSource)).Add("Blurt", () => new Blurt());
        var settings = (options ?? new PipelineOptions()) with { LogError = log.Enqueue, Notice = log.Enqueue };
        if (options is null)
            settings = settings with { Credential = PipelineCredential.Owner("a test built it") };
        var result = new PipelineLoader(registry).Load(Script.Parse($"{defaults}\n{source}\n    Blurt"), settings);
        await Assert.That(string.Join("\n", result.Diagnostics)).IsEmpty();
        await using (var pipeline = result.Pipeline!)
            await Wait.For(pipeline.RunAsync());
        return string.Join("\n", log);
    }

    private const string Secret = "swordfish";

    [Test]
    [Arguments("", true)]
    [Arguments("@sensitivity=benign", true)]
    [Arguments("@sensitivity=delicate", false)]
    [Arguments("@sensitivity=compromising", false)]
    [Arguments("@sensitivity=grave", false)]
    public async Task The_log_leaves_out_the_text_of_errors_about_messages_from_delicate_up(string mark, bool shown)
    {
        var log = await LogOf($"Prose \"{Secret}\" {mark}");

        await Assert.That(log.Contains(Secret, StringComparison.Ordinal)).IsEqualTo(shown).Because(log);
        if (!shown)
        {
            await Assert.That(log).Matches(@"^error from Blurt #2, on a \w+ message \([0-9a-f-]{36}\): InvalidOperationException\. Its text is hidden, as it may quote the message\.$");
        }
    }

    [Test]
    [Arguments(Compromising, "compromising", true)]
    [Arguments(Compromising, "delicate", true)]
    [Arguments(Delicate, "compromising", false)]
    [Arguments(Classified, "classified", true)]
    [Arguments(Classified, "grave", false)]
    public async Task Whoever_runs_a_pipeline_can_have_errors_shown_up_to_a_level_but_never_grave(Sensitivity reveal, string level, bool shown)
    {
        var log = await LogOf($"Prose \"{Secret}\" @sensitivity={level}", new PipelineOptions { Reveal = reveal });

        await Assert.That(log.Contains(Secret, StringComparison.Ordinal)).IsEqualTo(shown).Because(log);
    }

    [Test]
    public async Task A_pipeline_can_have_errors_shown_if_its_credential_may()
    {
        const string Source = $"Prose \"{Secret}\" @sensitivity=compromising";
        const string Reveal = "defaults\n    reveal = compromising";
        var stranger = new PipelineOptions { Credential = PipelineCredential.None("it came from a stranger") };

        var owners = await LogOf(Source, defaults: Reveal);
        var narrowed = await LogOf(Source, defaults: Reveal + "\n#holds meep.sensitivity.reveal:delicate");
        var enough = await LogOf(Source, defaults: Reveal + "\n#holds meep.sensitivity.reveal:classified");
        var strangers = await LogOf(Source, stranger, Reveal);

        await Assert.That(owners).Contains(Secret);
        await Assert.That(enough).Contains(Secret);
        await Assert.That(narrowed).DoesNotContain(Secret);
        await Assert.That(narrowed).Contains("The text of errors about compromising messages stays hidden, whatever reveal says: ");
        await Assert.That(strangers).DoesNotContain(Secret);
    }

    [Test]
    [Arguments("reveal = grave", "Nothing shows the text of errors about a grave message.")]
    [Arguments("reveal = unmarked", "The text of errors about unmarked messages is always shown.")]
    [Arguments("reveal = everything", "everything isn't a level.")]
    public async Task Reveal_takes_a_level_whose_errors_are_hidden_but_not_grave(string setting, string expected)
    {
        var run = await TestRun.Start($"defaults\n    {setting}\nNumbers to=1", run: false);

        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    [Arguments("meep.sensitivity.reveal:grave", "nothing lets their text out")]
    [Arguments("meep.sensitivity.reveal:secrets", "is scoped by a level, delicate, compromising or classified")]
    [Arguments("meep.sensitivity.reveal:*", "is scoped by a level, delicate, compromising or classified")]
    public async Task The_permission_to_reveal_is_scoped_by_a_level(string permission, string expected)
    {
        var run = await TestRun.Start($"#holds {permission}\nNumbers to=1", run: false);

        await Assert.That(run.Diagnostics).Contains(expected);
        await Assert.That(PermissionName.Parse("meep.sensitivity.reveal:compromising").Covers(PermissionName.Parse("meep.sensitivity.reveal:delicate"))).IsTrue();
        await Assert.That(PermissionName.Parse("meep.sensitivity.reveal:compromising").Covers(PermissionName.Parse("meep.sensitivity.reveal:classified"))).IsFalse();
        await Assert.That(PermissionName.Parse("meep.sensitivity.reveal").Covers(PermissionName.Parse("meep.sensitivity.reveal:classified"))).IsTrue();
    }

    [Test]
    public async Task An_error_keeps_its_text_for_modules_that_handle_it()
    {
        var run = await TestRun.Start("""
            Say "swordfish" @sensitivity=classified
                Boom
                    Sink @errors
            """);

        await Assert.That(((ErrorMessage)run.At("Sink").Single()).Error).IsEqualTo("boom");
        await Assert.That(run.At("Sink").Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(run.Unhandled).IsEmpty();
    }

    [Test]
    public async Task A_refusal_says_what_was_needed_but_not_what_the_message_asked_for()
    {
        using var folder = new TemporaryFolder();
        var log = new ConcurrentQueue<string>();
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).Add(typeof(ProseSource));
        var result = new PipelineLoader(registry).Load(
            Script.Parse($$"""
                Prose "{{Secret}}" @sensitivity=compromising @trust=none
                    Save "{{folder.Path}}/{msg.Text}.txt"
                """),
            new PipelineOptions { LogError = log.Enqueue, Credential = PipelineCredential.Owner("a test built it") });
        await using (var pipeline = result.Pipeline!)
            await Wait.For(pipeline.RunAsync());

        await Assert.That(log.Single()).Contains("Save #2 needs meep.files.write, which this message doesn't have. The rest is hidden, as it may quote the message.");
        await Assert.That(log.Single()).DoesNotContain(Secret);
    }

    [Test]
    public async Task What_a_module_says_of_itself_is_left_out_once_it_has_taken_a_sensitive_message()
    {
        var notices = new ConcurrentQueue<string>();
        var builder = new PipelineBuilder(options: new PipelineOptions { Notice = notices.Enqueue });
        builder.Connect(
            builder.AddSource(() => new Messages(new Number(1), new Number(2) { Sensitivity = Delicate }, new Number(3))),
            builder.Add(() => new Map<Number>((n, c) =>
            {
                c.Notice($"took {n.Value}");
                c.Notice("took one", quotesMessages: false);
            })));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());

        await Assert.That(notices.Select(n => n[(n.IndexOf("#2", StringComparison.Ordinal) + 3)..])).IsEquivalentTo([
            "took 1", "took one",
            "said something about itself. It's hidden, as it may quote a delicate message.", "took one",
            "said something about itself. It's hidden, as it may quote a delicate message.", "took one",
        ]);
    }

    [Test]
    public async Task A_dry_run_doesnt_say_where_a_sensitive_message_would_have_gone()
    {
        var written = new ConcurrentQueue<string>();
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).Add(typeof(ProseSource));
        async Task Dry(string mark) =>
            await Wait.For(new PipelineLoader(registry).Load(
                Script.Parse($$"""
                    Prose "{{Secret}}" {{mark}}
                        Save "/tmp/{msg.Text}.txt"
                    """),
                new PipelineOptions { Dry = DryRun.Outlets, WouldHave = w => written.Enqueue(w.ToString()), Credential = PipelineCredential.Owner("a test built it") }).Pipeline!.RunAsync());

        await Dry("");
        await Dry("@sensitivity=delicate");

        await Assert.That(written.First()).Contains(Secret);
        await Assert.That(written.Last()).StartsWith("Save #2 would have acted on TextMessage ");
    }

    [Test]
    [NotInParallel("tracing")]
    public async Task Traces_leave_out_the_text_of_errors_about_sensitive_messages()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MeepTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        const string Traced = "traced-swordfish"; // no other test's

        async Task<string> TraceOf(string mark)
        {
            spans.Clear();
            using var folder = new TemporaryFolder();
            var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).Add(typeof(ProseSource)).Add("Blurt", () => new Blurt());
            var result = new PipelineLoader(registry).Load(
                Script.Parse($$"""
                    Prose "{{Traced}}" {{mark}} @trust=none
                        Blurt
                            WriteLine "handled" @errors
                        Save "{{folder.Path}}/{msg.Text}.txt"
                    """, "traced-levels.meep"),
                new PipelineOptions { LogError = _ => { }, Credential = PipelineCredential.Owner("a test built it") });
            await using (var pipeline = result.Pipeline!)
                await Wait.For(pipeline.RunAsync());
            return string.Join("\n", spans.Where(span => span.GetTagItem("meep.pipeline") is "traced-levels").SelectMany(span => span.TagObjects.Select(t => $"{t.Key}={t.Value}")
                .Append($"status={span.StatusDescription}")
                .Concat(span.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name}.{t.Key}={t.Value}")))));
        }

        var shown = await TraceOf("");
        var hidden = await TraceOf("@sensitivity=delicate");

        await Assert.That(shown).Contains($"meep.error=can't say {Traced}");
        await Assert.That(shown).Contains($"exception.exception.message=can't say {Traced}");
        await Assert.That(shown).Contains($"{Traced}.txt for meep.files.write");
        await Assert.That(hidden).DoesNotContain(Traced);
        await Assert.That(hidden).Contains("exception.exception.type=System.InvalidOperationException");
        await Assert.That(hidden).Contains(nameof(Blurt)).Because("where it was thrown can be shown");
        await Assert.That(hidden).Contains("meep.permission.reasons=It's hidden, as it may quote a delicate message.");
    }

    [Test]
    public async Task Meep_run_hides_errors_text_unless_asked_with_reveal()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("p.meep", $"""
            Interval 1ms count=1 payload="{Secret}" @sensitivity=compromising
                Fetch "{folder.Path}/{"{msg.Payload}"}.txt"
            """);

        async Task<string> Run(params string[] options)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            await Wait.For(MeepCommand.RunAsync(["run", .. options, file], output, error, CancellationToken.None));
            return $"{output}{error}";
        }

        await Assert.That(await Run()).DoesNotContain(Secret);
        await Assert.That(await Run()).Contains("on a compromising message (");
        await Assert.That(await Run("--reveal=delicate")).DoesNotContain(Secret);
        await Assert.That(await Run("--reveal=compromising")).Contains(Secret);
        await Assert.That(await Run("--reveal", "classified")).Contains(Secret);
        await Assert.That(await Run("--reveal=grave")).Contains("Nothing shows the text of errors about a grave message.");
        await Assert.That(await Run("--reveal=")).Contains("Empty text isn't a level.");
    }

    [Test]
    public async Task The_daemons_log_and_what_it_tells_its_clients_leave_out_the_text_of_errors()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("input.txt", Secret); // not in the pipeline, whose text clients can read
        string Pipeline(string mark) => $$"""
            Read "{{file}}" {{mark}}
                Fetch "{{folder.Path}}/{msg.Text}.txt"
            """;
        await using var lab = await DaemonLab.StartAsync(
            ("plain.meep", Pipeline("")),
            ("marked.meep", Pipeline("@sensitivity=compromising")),
            ("revealed.meep", "defaults\n    reveal = compromising\n" + Pipeline("@sensitivity=compromising")));

        await Wait.Until(() => new[] { "plain", "marked", "revealed" }.All(name => lab.Log.ToString().Contains($"[{name}] error from Fetch", StringComparison.Ordinal)));
        var lines = lab.Log.ToString().Split('\n');
        var told = JsonSerializer.Serialize(new object[]
        {
            await lab.Client.ListAsync(),
            await lab.Client.GetAsync("marked"),
            await lab.Client.GraphAsync("marked"),
            await lab.Client.StateAsync("marked", entries: true),
        });

        await Assert.That(lines.Where(l => l.Contains("[plain] error", StringComparison.Ordinal)).Single()).Contains(Secret);
        await Assert.That(lines.Where(l => l.Contains("[revealed] error", StringComparison.Ordinal)).Single()).Contains(Secret);
        await Assert.That(lines.Where(l => l.Contains("[marked]", StringComparison.Ordinal)).Any(l => l.Contains(Secret, StringComparison.Ordinal))).IsFalse();
        await Assert.That(told).DoesNotContain(Secret);
    }

    /// <summary>Throws, quoting the message.</summary>
    private sealed class Blurt : AInflection<Message>
    {
        protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"can't say {message.ToText()}");
    }

    /// <summary>Emits a message as it's flushed, which says nothing of what it was made from.</summary>
    private sealed class LastWord : AInflection<Number>
    {
        protected override ValueTask HandleAsync(Number message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            if (context.Finishing)
                context.Emit(new Word("the end"));
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Fails as it's flushed, about no message in particular.</summary>
    private sealed class FailsAtTheEnd : AInflection<Number>
    {
        protected override ValueTask HandleAsync(Number message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.Keep(message);
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("boom");
    }

    /// <summary>A source of things that are sensitive by their nature.</summary>
    [Sensitivity(Compromising)]
    private sealed class Mailbox : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            context.Emit(new Word("dear diary"));
            return Task.CompletedTask;
        }
    }
}

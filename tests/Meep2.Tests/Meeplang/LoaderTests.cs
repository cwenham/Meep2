using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

public class LoaderTests
{
    private static string Counts(IEnumerable<Message> messages) => Wait.Join(messages.Cast<Tick>().Select(t => t.Count));

    [Test]
    public async Task A_staircase_pipeline_runs()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=3
                Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Counts(run.At("Sink"))).IsEqualTo("1,2,3");
    }

    [Test]
    public async Task Modules_at_the_same_indentation_are_branches()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=2
                Sink as Left
                Sink as Right
            """);

        await Assert.That(Counts(run.At("Left"))).IsEqualTo("1,2");
        await Assert.That(Counts(run.At("Right"))).IsEqualTo("1,2");
    }

    [Test]
    public async Task Where_filters_with_a_typed_condition()
    {
        var run = await TestRun.Start("""
            const Minimum = 2
            Interval 10ms count=4
                Where msg.Count >= Minimum
                    Sink
            """);

        await Assert.That(Counts(run.At("Sink"))).IsEqualTo("2,3,4");
    }

    [Test]
    public async Task Plus_lines_merge_several_sources_into_one_module()
    {
        var run = await TestRun.Start("""
            + Interval 10ms count=2 payload="a"
            + Interval 10ms count=3 payload="b"
            Sink
            """);

        var payloads = run.At("Sink").Cast<Tick>().Select(t => t.Payload).Order();
        await Assert.That(Wait.Join(payloads)).IsEqualTo("a,a,b,b,b");
    }

    [Test]
    public async Task Every_end_of_a_plus_chain_feeds_the_next_line()
    {
        var run = await TestRun.Start("""
            + Interval 10ms count=3
                  Where msg.Count == 1
                  Where msg.Count == 3
            Sink
            """);

        await Assert.That(Wait.Join(run.At("Sink").Cast<Tick>().Select(t => t.Count).Order())).IsEqualTo("1,3");
    }

    [Test]
    public async Task Tap_receives_what_a_named_module_emits()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=2 as Clock

            Tap Clock
                Sink
            """);

        await Assert.That(Counts(run.At("Sink"))).IsEqualTo("1,2");
    }

    [Test]
    public async Task Tap_with_errors_receives_only_errors_and_they_are_handled()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=2
                Boom as Broken
                    Sink as Normal

            Tap Broken @errors
                Sink as Errors
            """);

        await Assert.That(run.At("Errors").Count).IsEqualTo(2);
        await Assert.That(run.At("Errors").All(m => m is ErrorMessage { Error: "boom" })).IsTrue();
        await Assert.That(run.At("Normal").Count).IsEqualTo(2); // errors also go down Boom's own branch
        await Assert.That(run.Unhandled.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Errors_skip_a_module_whose_expressions_dont_fit_them()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=2
                Boom
                    Where msg.Count > 0
                        Sink
            """);

        await Assert.That(run.At("Sink").Count).IsEqualTo(2);
        await Assert.That(run.At("Sink").All(m => m is ErrorMessage)).IsTrue();
    }

    [Test]
    public async Task Where_drops_messages_its_condition_doesnt_fit()
    {
        // Q362: a Number has no Count, so Where drops it rather than letting it past, and says so at load.
        var dropped = await TestRun.Start("""
            + Interval 10ms count=2
            + Numbers 2
            Where msg.Count > 0
                Sink
            """);
        var kept = await TestRun.Start("""
            + Interval 10ms count=2
            + Numbers 2
            Where msg is Number or msg.Count > 1
                Sink
            """);
        var quiet = await TestRun.Start("""
            + Interval 10ms count=2
            + Numbers 2
            Where msg is Tick and msg.Count > 0
                Sink
            """);

        await Assert.That(dropped.At("Sink").All(m => m is Tick)).IsTrue();
        await Assert.That(dropped.At("Sink").Count).IsEqualTo(2);
        await Assert.That(dropped.Diagnostics).Contains("Where drops every Number, since Number has no 'Count'.");
        await Assert.That(kept.Diagnostics).IsEqualTo("");
        await Assert.That(Wait.Join(kept.At("Sink").Select(m => m is Number n ? $"n{n.Value}" : $"t{((Tick)m).Count}").Order())).IsEqualTo("n1,n2,t2");
        await Assert.That(quiet.Diagnostics).IsEqualTo("");
        await Assert.That(quiet.At("Sink").All(m => m is Tick)).IsTrue();
    }

    [Test]
    public async Task A_type_test_narrows_the_rest_of_an_and()
    {
        // Q113: after msg is ErrorMessage, msg is an ErrorMessage, so the condition fits a Tick too and keeps it out,
        // where before the Tick skipped the Where and went on to Sink.
        var ticks = await TestRun.Start("""
            Interval 10ms count=2
                Where msg is ErrorMessage and msg.Error.Contains("boom")
                    Sink
            """);
        var errors = await TestRun.Start("""
            Interval 10ms count=2
                Boom
                    Where msg is ErrorMessage and msg.Error == "boom" or msg is Tick and msg.Count > 5
                        Sink
            """);
        var typo = await TestRun.Start("""
            Interval 10ms count=1
                Where msg is ErrorMessage and msg.Eror == "boom"
                    Sink
            """, run: false);

        await Assert.That(ticks.Diagnostics).IsEqualTo("");
        await Assert.That(ticks.At("Sink").Count).IsEqualTo(0);
        await Assert.That(errors.At("Sink").Count).IsEqualTo(2);
        await Assert.That(errors.At("Sink").All(m => m is ErrorMessage)).IsTrue();
        await Assert.That(typo.Diagnostics).Contains("ErrorMessage has no 'Eror'. Did you mean 'Error'?");
    }

    [Test]
    public async Task Templates_use_constants_and_message_members()
    {
        var run = await TestRun.Start("""
            const Greeting = "tick"
            Interval 10ms count=2
                WriteLine "{Greeting} {msg.Count:00}"
            """);

        await Assert.That(run.Output.ToString().ReplaceLineEndings("\n")).IsEqualTo("tick 01\ntick 02\n");
    }

    [Test]
    public async Task A_source_registered_by_its_verb_attribute_takes_its_parameters()
    {
        var run = await TestRun.Start("""
            Numbers 3
                Where msg.Value != 2
                    Sink
            """);

        await Assert.That(Wait.Join(run.At("Sink").Cast<Number>().Select(n => n.Value))).IsEqualTo("1,3");
    }

    [Test]
    public async Task Defaults_set_the_pipelines_buffer_size()
    {
        var run = await TestRun.Start("""
            defaults
                buffer = 50
            Interval 10ms count=1
                Sink
            """, run: false);

        await Assert.That(run.Result.Pipeline!.Options.BufferSize).IsEqualTo(50);
    }

    [Test]
    [Arguments("Intervall 1s", "(1,1): error: There's no module called Intervall. Did you mean 'Interval'?")]
    [Arguments("Interval 1s cuont=3", "(1,13): error: Interval has no parameter called cuont. Did you mean 'count'?")]
    [Arguments("Interval", "(1,1): error: Interval needs a value after its name, for its schedule.")]
    [Arguments("Interval 0s", "(1,10): error: The period must be longer than zero.")]
    [Arguments("Interval 1s count=\"x\"", "(1,19): error: Expected a whole number, but this is the text \"x\".")]
    [Arguments("Interval 1s count=2.5", "(1,19): error: Expected a whole number, but this is the number 2.5.")]
    [Arguments("Interval 1s count=10000000000000000000", "(1,19): error: Expected a whole number from -9,223,372,036,854,775,808 to 9,223,372,036,854,775,807, but this is the number 10000000000000000000.")]
    [Arguments("Interval 1s @bypass", "(1,13): error: Interval is a source, so @bypass doesn't apply to it.")]
    [Arguments("Interval 1s\n    Where msg.Count > 1 @expires=0s", "(2,34): error: Expiry needs a duration longer than zero, as in @expires=5s, or none.")]
    [Arguments("Where msg.Count > 1", "(1,1): error: Nothing feeds Where. Indent it under a source, or feed it with + lines above it.")]
    [Arguments("+ Where msg.Count > 1\nSink", "(1,3): error: A + line starts a chain of its own, so it needs a source or a Tap, not Where.")]
    [Arguments("Interval 1s\n    Interval 2s", "(2,5): error: Interval is a source, so it can't go under another module.")]
    [Arguments("Tap Clock\n    Sink", "(1,5): error: There's no module called Clock.")]
    [Arguments("Interval 1s\n    Sink\nTap Interval\n    Sink as Out", "(3,5): error: There's no module called Interval. Modules are found by name, so give the Interval you mean a name with 'as', and use that.")]
    [Arguments("Interval 1s as Clock\nTap Clok\n    Sink", "(2,5): error: There's no module called Clok. Did you mean 'Clock'?")]
    [Arguments("Interval 1s\n    Extract \"$.x\"", "(2,5): error: Extract takes IHasText, but only Tick can reach it, so it would never receive anything.")]
    [Arguments("Interval 1s\n    Where msg.Cuont > 1", "(2,15): error: Tick has no 'Cuont'. Did you mean 'Count'?")]
    [Arguments("Interval 1s as A\nInterval 2s as A", "(2,16): error: There's already a module called A.")]
    [Arguments("const Bad = msg.Count\nInterval 1s", "(1,13): error: msg is only there when a message arrives, so it can't be used here.")]
    [Arguments("Interval 1s\n    Extract \"x.y\"", "(2,13): error: A JSONPath query starts with $ in the JSONPath query x.y (at character 1).")]
    [Arguments("const Key = secret(\"api-key\")\nInterval 1s", "(1,13): error: secret() isn't supported yet. It arrives with the secret store.")]
    [Arguments("Interval 1s\n    Fetch.HTTPGet \"https://example.com\"", "(2,5): error: Fetch has no inflection called HTTPGet.")]
    [Arguments("Interval 1s\n    Fetch.Fiel \"~/x.json\"", "(2,5): error: Fetch has no inflection called Fiel. Did you mean 'File'?")]
    [Arguments("Interval 1s\n    Fetch.HTTP '~/x.json'", "(2,16): error: None of Fetch's inflections can do this: HTTP needs an http or https address, not ~/x.json.")]
    [Arguments("+ Read 'x.json'\n+ Interval 1s\nExtract \"$.x\"", "(3,1): error: Tick can reach Extract, but Extract doesn't take it. Put Where msg is FileText above Extract to keep it out, or add @bypass to let it go past.")]
    [Arguments("Interval 1s\n    Echo", "(2,5): error: Echo can't choose between Loud and Quiet for Tick. Name one, as in Echo.Loud.")]
    [Arguments("Interval 1s @accept-expired", "(1,13): error: Interval is a source, so @accept-expired doesn't apply to it.")]
    [Arguments("defaults\n    expires = 0s\nInterval 1s", "(2,15): error: Expiry needs a duration longer than zero, as in expires = 5s, or none.")]
    [Arguments("defaults\n    on-error = log, stop-branch after five in 1s\nInterval 1s", "(2,21): error: stop-branch needs a number of failures and a time, as in stop-branch after 5 in 1s, or never.")]
    [Arguments("defaults\n    on-error = restart soon\nInterval 1s", "(2,16): error: restart needs a delay and a number of failures in a row, as in restart after 100ms up to 3 times, or never.")]
    [Arguments("defaults\n    on-error = log, log\nInterval 1s", "(2,21): error: This error policy sets log or ignore twice.")]
    [Arguments("defaults\n    on-error = loud\nInterval 1s", "(2,16): error: 'loud' isn't part of an error policy.")]
    [Arguments("Interval 1s\n    Where msg.Count > 1 @on-error=\"stop-pipeline at 5%\"", "(2,36): error: stop-pipeline is for the whole pipeline, so it goes in the defaults block's on-error, not on a module.")]
    public async Task Mistakes_are_reported_with_their_position(string text, string expected)
    {
        var run = await TestRun.Start(text, run: false);

        await Assert.That(run.Result.Succeeded).IsFalse();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task A_number_with_too_many_digits_is_reported_where_it_is_written()
    {
        var run = await TestRun.Start("const Huge = 1" + new string('0', 1000) + "\nInterval 1s", run: false);

        await Assert.That(run.Diagnostics).Contains("(1,14): error: This number has more than 1,000 digits, which is more than Meeplang works with.");
    }

    [Test]
    public async Task An_expression_after_a_module_that_doesnt_declare_its_output_gets_a_warning()
    {
        var run = await TestRun.Start("""
            Interval 10ms count=1
                Sink as First
                    Where msg.Anything == 1
            """, run: false);

        await Assert.That(run.Result.Succeeded).IsTrue();
        await Assert.That(run.Diagnostics).Contains("warning: Meeplang can't check msg.Anything == 1 before the pipeline runs");
    }

    [Test]
    [Arguments("Where msg.Anything == 1", "can't check msg.Anything == 1")]
    [Arguments("Where msg.Anything == 1 loud=true", "has no parameter called loud")]
    public async Task A_problem_under_a_Distribute_is_reported_once_not_once_for_each_copy(string line, string problem)
    {
        var run = await TestRun.Start($"""
            Interval 10ms count=1
                Sink as First
                    Distribute 4
                        {line}
            """, run: false);

        await Assert.That(run.Result.Diagnostics.Count(d => d.Message.Contains(problem, StringComparison.Ordinal))).IsEqualTo(1).Because(run.Diagnostics);
    }
}

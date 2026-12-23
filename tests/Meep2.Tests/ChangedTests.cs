using System.Collections.Concurrent;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Hashing;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;
using Meep2.Tests.Support;
using static TUnit.Assertions.Enums.CollectionOrdering;

namespace Meep2.Tests;

/// <summary>The Changed verb, and what it shares with Watch existing=changed (changed.md, Q692–Q706, Q747).</summary>
public class ChangedTests
{
    private static StateSettings In(TemporaryFolder temp) => new()
    {
        Folder = Path.Combine(temp.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = () => true,
    };

    private static IEnumerable<string> Words(TestRun run, string module = "Sink") =>
        run.At(module).OfType<Said>().Select(s => $"{s.Text}@{s.Device}");

    private static string Errors(TestRun run) =>
        string.Join("\n", run.Received.Select(r => r.Message).OfType<ErrorMessage>().Concat(run.Unhandled).Select(e => e.Error));

    [Test]
    public async Task Only_a_value_that_differs_from_the_last_for_its_key_goes_through()
    {
        var run = await TestRun.Start("""
            Say "up@a, up@b, up@a, down@a, up@b, down@a, up@a"
                Changed msg.Text by msg.Device
                    Sink
            """);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Words(run)).IsEquivalentTo(new[] { "up@a", "up@b", "down@a", "up@a" }, Matching);
    }

    [Test]
    public async Task Without_a_key_theres_one_value_and_without_a_value_its_the_whole_message()
    {
        var run = await TestRun.Start("""
            Say "up@a, up@b, up@b, down@b" as Words
                Changed msg.Text
                    Sink as OneValue
                Changed
                    Sink as Whole
                Changed by msg.Text
                    Sink as WholeByText
            """);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Words(run, "OneValue")).IsEquivalentTo(new[] { "up@a", "down@b" }, Matching);
        await Assert.That(Words(run, "Whole")).IsEquivalentTo(new[] { "up@a", "up@b", "down@b" }, Matching);
        await Assert.That(Words(run, "WholeByText")).IsEquivalentTo(new[] { "up@a", "up@b", "down@b" }, Matching);
    }

    [Test]
    public async Task What_goes_on_is_a_copy_whose_family_reaches_back()
    {
        var run = await TestRun.Start("""
            Say "up" as Button
                Changed msg.Text
                    Sink
            """);
        var said = run.At("Sink").OfType<Said>().Single();
        await Assert.That(said.Parent).IsTypeOf<Said>();
        await Assert.That(said.Fam["Button"]).IsSameReferenceAs(said.Parent);
    }

    [Test]
    public async Task An_outcome_that_comes_as_its_looked_for_isnt_lost()
    {
        // Each outcome comes on one thread while another asks for what has finished, as a flush does.
        for (var round = 0; round < 200; round++)
        {
            var state = ModuleState.InMemory();
            var remembered = new RememberedOnFinish<int, int>(state, state.Map<int, int>("seen"));
            var outcomes = Enumerable.Range(0, 200).Select(_ => new TaskCompletionSource<MessageOutcome>()).ToList();
            for (var key = 0; key < outcomes.Count; key++)
                remembered.Passing(key, key, outcomes[key].Task);
            var finishing = Task.Run(() => outcomes.ForEach(outcome => outcome.SetResult(MessageOutcome.Completed)));
            while (!finishing.IsCompleted)
                remembered.Settle();
            await finishing;
            await Assert.That(remembered.Remembered().Count).IsEqualTo(outcomes.Count);
        }
    }

    [Test]
    public async Task What_it_remembers_carries_on_through_a_restart_with_saved_state()
    {
        using var temp = new TemporaryFolder();
        const string text = "Say \"{0}\"\n    Changed msg.Text by msg.Device\n        Sink";
        var first = await TestRun.Start(text.Replace("{0}", "up@a, up@b"), state: In(temp));
        var second = await TestRun.Start(text.Replace("{0}", "up@a, down@b"), state: In(temp));
        await Assert.That(Words(first)).IsEquivalentTo(new[] { "up@a", "up@b" }, Matching);
        await Assert.That(Words(second)).IsEquivalentTo(new[] { "down@b" }, Matching);
    }

    [Test]
    [Arguments("Boom")] // unhandled
    [Arguments("Boom\n            Sink @errors as Handled")] // handled
    public async Task A_message_whose_work_failed_goes_through_again(string work)
    {
        using var temp = new TemporaryFolder();
        var text = $"Say \"up@a, up@a\"\n    Changed msg.Text by msg.Device\n        {work}\n        Sink";
        var first = await TestRun.Start(text, state: In(temp));
        var second = await TestRun.Start(text, state: In(temp));
        // Say waits for each word to be done with, so the second finds the first has failed.
        await Assert.That(Words(first)).IsEquivalentTo(new[] { "up@a", "up@a" }, Matching);
        await Assert.That(Words(second)).IsEquivalentTo(new[] { "up@a", "up@a" }, Matching);
    }

    [Test]
    public async Task The_same_value_doesnt_go_through_twice_while_the_first_is_being_done()
    {
        // Prose sends all three at once, and the first is still being dawdled over as the others come.
        var run = await TestRun.Start("""
            Prose "same" times=3
                Changed msg.Text
                    Dawdle
                        Sink
            """);
        await Assert.That(run.At("Sink").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task An_error_can_be_the_value_as_for_a_site_thats_up_or_down()
    {
        var run = await TestRun.Start("""
            Say "ok, bad, bad, bad, ok, ok"
                Fragile as Site
                    Changed (msg is ErrorMessage) by "example.com"
                        Sink as Down @errors
                        Where msg is not ErrorMessage
                            Sink as Up
            """);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Down").Count()).IsEqualTo(1);
        await Assert.That(run.At("Up").Count()).IsEqualTo(2);
        await Assert.That(run.Unhandled.Count).IsEqualTo(0); // a repeated error is dealt with, by being dropped
    }

    [Test]
    public async Task Forget_lets_a_key_go_so_its_value_goes_through_again()
    {
        using var temp = new TemporaryFolder();
        var time = new FakeTime();
        const string text = "Say \"up@a\"\n    Changed msg.Text by msg.Device forget=1d\n        Sink";
        var counts = new List<int>();
        foreach (var away in new[] { 0, 20, 20, 30 }) // 20 h is within a day of when it was last seen, even unchanged
        {
            time.Advance(TimeSpan.FromHours(away));
            var run = await TestRun.Start(text, state: In(temp), time: time);
            counts.Add(run.At("Sink").Count());
        }
        await Assert.That(counts).IsEquivalentTo(new[] { 1, 0, 0, 1 }, Matching);
    }

    [Test]
    public async Task Past_its_limit_new_keys_go_through_unremembered_and_it_says_so_once()
    {
        var run = await TestRun.Start("""
            Say "up@a, up@b, up@b, up@c, up@a"
                Changed msg.Text by msg.Device limit=1
                    Sink @no-errors
                    Sink as Errors @errors
            """);
        await Assert.That(Words(run)).IsEquivalentTo(new[] { "up@a", "up@b", "up@b", "up@c" }, Matching);
        await Assert.That(run.At("Errors").OfType<ErrorMessage>().Select(e => e.Error).Single()).Contains("already remembers 1 keys, its limit");
    }

    private const string Rounds = """
        Rounds "{0}" as Tick
            Extract split=lines
                Changed msg.Text by msg.Text per fam.Tick
                    Sink
        """;

    private static IEnumerable<string> Seen(TestRun run) => run.At("Sink").Select(m => m switch
    {
        TextPart part => part.Text,
        Gone gone => "-" + gone.Key,
        _ => m.ToString()!,
    });

    [Test]
    public async Task A_key_that_doesnt_come_in_a_round_is_gone_once()
    {
        var run = await TestRun.Start(Rounds.Replace("{0}", "a b c|a c|a c|a b c"));
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(Seen(run)).IsEquivalentTo(new[] { "a", "b", "c", "-b", "b" }, Matching);
        var gone = run.At("Sink").OfType<Gone>().Single();
        await Assert.That(gone.Fam["Tick"]).IsTypeOf<TextMessage>();
        await Assert.That(((TextMessage)gone.Fam["Tick"]!).Text).IsEqualTo("a\nc");
    }

    [Test]
    public async Task A_key_that_went_while_the_pipeline_was_stopped_is_gone_after_it_starts_again()
    {
        using var temp = new TemporaryFolder();
        _ = await TestRun.Start(Rounds.Replace("{0}", "a b c"), state: In(temp));
        var second = await TestRun.Start(Rounds.Replace("{0}", "a c"), state: In(temp));
        var third = await TestRun.Start(Rounds.Replace("{0}", "a c"), state: In(temp));
        await Assert.That(Seen(second)).IsEquivalentTo(new[] { "-b" }, Matching);
        await Assert.That(Seen(third)).IsEmpty();
    }

    [Test]
    public async Task A_round_with_an_error_before_Changed_says_nothing_is_gone()
    {
        var run = await TestRun.Start("""
            Rounds "a b c|a bad c|a c" as Tick
                Extract split=lines
                    Fragile
                        Changed msg.Text by msg.Text per fam.Tick
                            Sink @no-errors
                        Sink as Errors @errors
            """);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Seen(run)).IsEquivalentTo(new[] { "a", "b", "c", "-b" }, Matching);
        var gone = run.At("Sink").OfType<Gone>().Single();
        await Assert.That(((TextMessage)gone.Fam["Tick"]!).Text).IsEqualTo("a\nc"); // the third round, not the second
    }

    [Test]
    public async Task An_error_after_Changed_doesnt_stop_a_round_saying_whats_gone()
    {
        var run = await TestRun.Start("""
            Rounds "a bad c|a c" as Tick
                Extract split=lines
                    Changed msg.Text by msg.Text per fam.Tick
                        Sink
                        Where msg is TextPart
                            Fragile
                                Sink as Rest
            """);
        await Assert.That(Seen(run)).IsEquivalentTo(new[] { "a", "bad", "c" }, Matching); // bad failed, so it was never remembered
        var second = await TestRun.Start("""
            Rounds "a b c|a bad c" as Tick
                Extract split=lines
                    Changed msg.Text by msg.Text per fam.Tick
                        Sink
                        Where msg is TextPart
                            Fragile
                                Sink as Rest
            """);
        await Assert.That(Seen(second)).IsEquivalentTo(new[] { "a", "b", "c", "bad", "-b" }, Matching);
    }

    [Test]
    [Arguments("Say \"a\"\n    Changed msg.Text per fam.Say\n        Sink", "needs by with per")]
    [Arguments("Say \"a\"\n    Changed msg.Text by msg.Device per fam.Nowhere\n        Sink", "There's no module called Nowhere")]
    [Arguments("defaults\n    merge = on\nSay \"a\"\n    Changed msg.Text\n        Sink", "Changed keeps state that can't merge")]
    public async Task Mistakes_are_found_when_it_loads(string text, string expected)
    {
        var run = await TestRun.Start(text);
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task A_value_is_hashed_by_what_it_holds()
    {
        static ulong Json(string text) => StableHash.OfValue(System.Text.Json.JsonDocument.Parse(text).RootElement);

        await Assert.That(StableHash.OfValue(new Said("up", "a"))).IsEqualTo(StableHash.OfValue(new Said("up", "a")));
        await Assert.That(StableHash.OfValue(new Said("up", "a"))).IsNotEqualTo(StableHash.OfValue(new Said("upa", "")));
        await Assert.That(StableHash.OfValue(1)).IsEqualTo(StableHash.OfValue("1"));
        await Assert.That(StableHash.OfValue(null)).IsNotEqualTo(StableHash.OfValue(""));
        await Assert.That(StableHash.OfValue(new[] { "a", "b" })).IsNotEqualTo(StableHash.OfValue(new[] { "ab" }));
        await Assert.That(StableHash.OfValue(new[] { "a", "b" })).IsEqualTo(StableHash.OfValue(new List<object> { "a", "b" }));
        await Assert.That(Json("""{"a": 1.50, "b": [true, null]}""")).IsEqualTo(Json("""{ "b": [true, null], "a": 1.5 }"""));
        await Assert.That(Json("""{"a": {"b": 1}}""")).IsNotEqualTo(Json("""{"a": {"b": 2}}"""));
        static Batched Batch(params string[] texts) => new() { Parents = new Parents(texts.Select(t => (Message)new TextMessage(t)).ToList()) };
        await Assert.That(StableHash.OfValue(Batch("a", "b"))).IsEqualTo(StableHash.OfValue(Batch("a", "b")));
        await Assert.That(StableHash.OfValue(Batch("a", "b"))).IsNotEqualTo(StableHash.OfValue(Batch("a", "c")));
    }

    [Test]
    public async Task Outcomes_that_come_out_of_order_leave_the_latest_value_remembered()
    {
        var state = ModuleState.InMemory();
        var known = new RememberedOnFinish<string, long>(state, state.Map<string, long>("values"));
        TaskCompletionSource<MessageOutcome> one = new(), two = new(), three = new();
        known.Passing("k", 1, one.Task);
        known.Passing("k", 2, two.Task);
        known.Passing("k", 3, three.Task);
        await Assert.That(known.TryGetLatest("k", out var latest) ? latest : 0).IsEqualTo(3);
        await Assert.That(known.Remembered()).IsEmpty();

        two.SetResult(MessageOutcome.Completed);
        one.SetResult(MessageOutcome.Completed); // later, but for an older value
        await Assert.That(known.Remembered().Single().Value).IsEqualTo(2);
        await Assert.That(known.TryGetLatest("k", out latest) ? latest : 0).IsEqualTo(3);

        three.SetResult(MessageOutcome.Errored);
        await Assert.That(known.TryGetLatest("k", out latest) ? latest : 0).IsEqualTo(2);

        var gone = new TaskCompletionSource<MessageOutcome>();
        known.Removing("k", gone.Task);
        await Assert.That(known.TryGetLatest("k", out _)).IsFalse();
        await Assert.That(known.Remembered().Count).IsEqualTo(1);
        gone.SetResult(MessageOutcome.Completed);
        await Assert.That(known.Remembered()).IsEmpty();
    }
}

/// <summary>Emits a text for each round, its words on lines of their own, each once the last is done with.</summary>
[Verb("Rounds")]
[Emits(typeof(TextMessage))]
public sealed class RoundsSource(RoundsSourceParameters parameters) : ASource
{
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var round in parameters.Rounds.Split('|'))
        {
            await context.EmitTracked(new TextMessage(round.Replace(' ', '\n')));
            await Task.Delay(50, cancellationToken); // for what's said of the round once it's done
        }
    }
}

/// <summary>Parameters for <see cref="RoundsSource"/>.</summary>
public sealed record RoundsSourceParameters
{
    /// <summary>The rounds, separated by |, each of words separated by spaces.</summary>
    [Positional]
    public required string Rounds { get; init; }
}

/// <summary>Passes a message on, but fails on one whose text is "bad".</summary>
[Verb("Fragile")]
[EmitsInput]
public sealed class Fragile : AInflection<IHasText>
{
    protected override ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message.Text == "bad")
            context.EmitError("bad");
        else
            context.Emit((Message)message);
        return ValueTask.CompletedTask;
    }
}

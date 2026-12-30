using Meep2.Runtime;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The warning about a module that follows instructions in the text it's given, as one that asks a language model does, where
/// text from outside, something sensitive and a way off the machine meet (sensitivity.md, Q856).
/// </summary>
public class FollowsInstructionsTests
{
    private const string News = "Fetch \"https://example.com/news\"";
    private const string Secret = "Prose \"swordfish\" @sensitivity=compromising";
    private const string Send = "Send \"https://example.com/out\" @clear=compromising";

    // An adviser given a page and something else, with lines below it.
    private static string Advised(string page, string other, string adviser, params string[] below) =>
        $"+ Interval 1h\n    {page}\n+ {other}\n{adviser}\n" + string.Concat(below.Select((line, i) => $"{new string(' ', (i + 1) * 4)}{line}\n"));

    private static async Task<string> SaidOf(string text)
    {
        var run = await TestRun.Start(text, run: false);
        await Assert.That(run.Result.Pipeline).IsNotNull().Because(run.Diagnostics);
        return run.Diagnostics;
    }

    [Test]
    public async Task Text_from_outside_something_sensitive_and_a_way_to_send_are_worth_a_warning_where_they_meet()
    {
        var said = await SaidOf(Advised(News, Secret, "Advise", Send));

        await Assert.That(said).IsEqualTo(
            "test.meep(4,1): warning: Advise follows instructions in the text it's given, and text from outside reaches it, from Fetch on line 2. "
            + "So does something compromising, from Prose on line 3, and Send on line 5 can send what Advise makes off this machine. "
            + "Whoever wrote the text could have Advise put what's compromising in there. Keep one or the other from reaching Advise, or take the details out on a line between Advise and Send, and say so there with @lower.");
    }

    [Test]
    // Without text from outside.
    [Arguments("Render meep'a page'", Secret, "Advise", Send)]
    // From outside, but the line says to trust it.
    [Arguments(News + " @trust=all", Secret, "Advise", Send)]
    // Nothing sensitive.
    [Arguments(News, "Prose \"swordfish\"", "Advise", Send)]
    // Nothing that sends.
    [Arguments(News, Secret, "Advise", "Save \"notes.txt\"")]
    [Arguments(News, Secret, "Advise", "Send \"http://localhost:9/out\"")]
    // The details are taken out on the way, by something the text has no say in.
    [Arguments(News, Secret, "Advise", "Render meep'clean' @lower=benign", "Send \"https://example.com/out\"")]
    // A verb that follows no instructions.
    [Arguments(News, Secret, "Render meep'clean'", Send)]
    public async Task Two_of_the_three_are_no_cause_for_one(string page, string other, string adviser, params string[] below)
    {
        await Assert.That(await SaidOf(Advised(page, other, adviser, below))).IsEmpty();
    }

    [Test]
    public async Task Its_own_word_that_the_details_are_out_isnt_taken()
    {
        // The Send isn't cleared for anything, and needn't be: what reaches it is marked benign.
        var said = await SaidOf(Advised(News, Secret, "Advise @lower=benign", "Send \"https://example.com/out\""));

        await Assert.That(said).Contains("warning: Advise follows instructions")
            .And.Contains("The @lower on Advise's own line doesn't count for this, as the text could ask for the details to be left in.");
        await Assert.That(await SaidOf(Advised(News, Secret, "Advise @lower=benign", "Save \"notes.txt\""))).IsEmpty();
        await Assert.That(await SaidOf(Advised(News, Secret, "Advise @lower=delicate", "Render meep'clean' @lower=benign", "Send \"https://example.com/out\""))).IsEmpty();
    }

    [Test]
    public async Task A_send_that_would_refuse_it_is_said_once()
    {
        var run = await TestRun.Start(Advised(News, Secret, "Advise", "Send \"https://example.com/out\""), run: false);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(run.Diagnostics).Contains("error: What reaches Send is compromising, from Prose on line 3");
    }

    [Test]
    public async Task What_only_some_messages_are_and_ways_out_further_down_count_too()
    {
        var said = await SaidOf(Advised(News, "Prose \"swordfish\"\n    Mark classified where msg.Text != \"\"", "Advise", "Where msg.Text != \"\"", "Send \"https://example.com/out\" @clear=classified"));

        await Assert.That(said).Contains("So does something that can be classified, from Mark on line 4, and Send on line 7 can send");
    }

    [Test]
    public async Task A_script_that_may_send_is_a_way_out()
    {
        var said = await SaidOf(Advised(News, Secret, "Advise", "Run holds=\"meep.network.send\" @clear=compromising\n        script = lua:\n            return \"sent\""));

        await Assert.That(said).Contains("Run on line 5 can send what Advise makes off this machine");
    }
}

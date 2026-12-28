using System.Text.Json;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>How bad something is, with a choice below zero and in an order that isn't the alphabet's.</summary>
public enum Rating : sbyte
{
    Fine = -1,
    Unknown = 0,
    Poor = 1,
    Awful = 2,
}

/// <summary>A message with members that are an enumeration's.</summary>
public sealed record Rated(Rating Rating, Rating? Before = null, string Text = "") : Message;

/// <summary>An enumeration's choices in expressions, written by name (enums.md, Q920–Q927).</summary>
public class ChoiceTests
{
    private static CompiledComputed<T> Compile<T>(string text, Dictionary<string, ConstantValue>? constants = null)
    {
        var syntax = MeeplangParser.ParseExpression(text, out var diagnostics)
            ?? throw new InvalidOperationException(string.Join("; ", diagnostics));
        return new CompiledComputed<T>(syntax, new CompileScope(constants ?? [], _ => null, _ => null, []), text);
    }

    [Test]
    [Arguments("msg.Rating == poor")]
    [Arguments("msg.Rating == Poor")]
    [Arguments("msg.Rating == 'poor'")]
    [Arguments("msg.Rating == \"Poor\"")]
    [Arguments("poor == msg.Rating")]
    [Arguments("'Poor' == msg.Rating")]
    [Arguments("msg.Rating != awful")]
    [Arguments("msg.Rating > unknown and msg.Rating < awful")]
    [Arguments("fine < msg.Rating")]
    [Arguments("msg.Rating >= poor and msg.Rating <= poor")]
    [Arguments("not (msg.Rating < poor)")]
    [Arguments("msg.Rating == msg.Text")]
    [Arguments("msg.Text == msg.Rating")]
    public async Task A_choice_is_compared_by_name_and_in_the_order_its_declared(string condition)
    {
        await Assert.That(Compile<bool>(condition).Evaluate(new Rated(Rating.Poor, Text: "poor"))).IsTrue();
        await Assert.That(Compile<bool>(condition).Evaluate(new Rated(Rating.Poor, Text: "POOR"))).IsTrue();
    }

    [Test]
    public async Task A_choice_below_zero_comes_before_the_others()
    {
        var below = Compile<bool>("msg.Rating < unknown");

        await Assert.That(below.Evaluate(new Rated(Rating.Fine))).IsTrue();
        await Assert.That(below.Evaluate(new Rated(Rating.Unknown))).IsFalse();
        await Assert.That(below.Evaluate(new Rated(Rating.Awful))).IsFalse();
        await Assert.That(Wait.Join(Choices.Names(typeof(Rating)))).IsEqualTo("fine,unknown,poor,awful");
    }

    [Test]
    public async Task A_choice_that_may_be_null_compares_as_other_values_do()
    {
        await Assert.That(Compile<bool>("msg.Before == poor").Evaluate(new Rated(Rating.Fine, Rating.Poor))).IsTrue();
        await Assert.That(Compile<bool>("msg.Before < awful").Evaluate(new Rated(Rating.Fine, Rating.Poor))).IsTrue();
        await Assert.That(Compile<bool>("msg.Before < awful").Evaluate(new Rated(Rating.Fine))).IsFalse();
        await Assert.That(Compile<bool>("msg.Before != poor").Evaluate(new Rated(Rating.Fine))).IsTrue();
        await Assert.That(Compile<bool>("(msg.Before ?? unknown) == unknown").Evaluate(new Rated(Rating.Fine))).IsTrue();
        await Assert.That(Compile<string>("\"{msg.Before ?? 'nothing yet'}\"").Evaluate(new Rated(Rating.Fine))).IsEqualTo("nothing yet");
        await Assert.That(Compile<string>("\"{msg.Rating}\"").Evaluate(new Rated(Rating.Fine))).IsEqualTo("Fine");
    }

    [Test]
    public async Task A_constant_comes_before_a_choice_of_the_same_name()
    {
        Dictionary<string, ConstantValue> constants = new() { ["poor"] = new("awful", typeof(string)) };

        await Assert.That(Compile<bool>("msg.Rating == poor", constants).Evaluate(new Rated(Rating.Awful))).IsTrue();
        await Assert.That(Compile<bool>("msg.Rating == 'poor'", constants).Evaluate(new Rated(Rating.Poor))).IsTrue();
    }

    [Test]
    [Arguments("msg.Rating == pour", "pour isn't one of Rating's choices: fine, unknown, poor, awful. Did you mean 'poor'?")]
    [Arguments("msg.Rating != 'Dreadful'", "Dreadful isn't one of Rating's choices: fine, unknown, poor, awful.")]
    [Arguments("msg.Rating == '1'", "1 isn't one of Rating's choices: fine, unknown, poor, awful.")]
    [Arguments("msg.Rating == ''", "Empty text isn't one of Rating's choices: fine, unknown, poor, awful.")]
    [Arguments("(msg.Before ?? pour) == poor", "pour isn't one of Rating's choices: fine, unknown, poor, awful. Did you mean 'poor'?")]
    [Arguments("msg.Rating < 2", "Can't compare a Rating with a number using <.")]
    [Arguments("msg.Rating == msg.Created.DayOfWeek", "Can't compare a Rating with a DayOfWeek.")]
    [Arguments("msg.Text == poor", "There's no constant called poor. If it's text, put it in quotes.")]
    public async Task What_isnt_a_choice_is_a_mistake_in_the_pipeline(string condition, string expected)
    {
        var problem = Assert.Throws<BindException>(() => Bind(condition));

        await Assert.That(problem.Message).IsEqualTo(expected);
    }

    private static void Bind(string condition)
    {
        var syntax = MeeplangParser.ParseExpression(condition, out _)!;
        ExpressionCompiler.Compile<bool>(syntax, new CompileScope(new Dictionary<string, ConstantValue>(), _ => null, _ => null, []), typeof(Rated));
    }

    [Test]
    public async Task Text_that_arrives_and_names_no_choice_equals_none_and_cant_be_ordered()
    {
        var message = new Rated(Rating.Poor, Text: "dreadful");

        await Assert.That(Compile<bool>("msg.Rating == msg.Text").Evaluate(message)).IsFalse();
        await Assert.That(Compile<bool>("msg.Rating != msg.Text").Evaluate(message)).IsTrue();
        var problem = Assert.Throws<EvaluationException>(() => Compile<bool>("msg.Rating < msg.Text").Evaluate(message));
        await Assert.That(problem.Message).Contains("dreadful isn't one of Rating's choices: fine, unknown, poor, awful.");
    }

    [Test]
    public async Task JSON_stays_text()
    {
        var json = new JsonMessage(JsonDocument.Parse("""{ "status": "open" }""").RootElement.Clone());

        await Assert.That(Compile<bool>("msg.status == 'open'").Evaluate(json)).IsTrue();
        var problem = Assert.Throws<EvaluationException>(() => Compile<bool>("msg.status == open").Evaluate(json));
        await Assert.That(problem.Message).Contains("There's no constant called open. If it's text, put it in quotes.");
    }

    [Test]
    public async Task A_pipeline_with_a_misspelt_choice_doesnt_load()
    {
        var misspelt = await TestRun.Start("Watch '/tmp'\n    Where msg.Event == delted\n        Sink", run: false);
        var quoted = await TestRun.Start("Watch '/tmp'\n    Where msg.Event == \"Delted\"\n        Sink", run: false);
        var right = await TestRun.Start("Watch '/tmp'\n    Where msg.Event != deleted\n        Sink", run: false);

        await Assert.That(misspelt.Result.Succeeded).IsFalse();
        await Assert.That(misspelt.Diagnostics).Contains("delted isn't one of FileEventKind's choices: found, created, changed, deleted. Did you mean 'deleted'?");
        await Assert.That(quoted.Result.Succeeded).IsFalse();
        await Assert.That(right.Diagnostics).IsEqualTo("");
    }

    [Test]
    public async Task A_template_can_take_a_choice_and_name_a_module_after_one()
    {
        using var folder = new TemporaryFolder();
        folder.Write("a.txt", "a");
        await using var running = TestRun.Begin($$"""
            template Only(Kind)
                Where msg.Event == Kind
                    Where msg.Event == found as found
            Watch '{{folder.Path}}' existing=true settle=20ms
                Only found as First
                    Sink
            """);

        await Wait.Until(() => running.Run.At("Sink").Count >= 1);
        await Assert.That(running.Run.At("Sink").OfType<FileEvent>().Single().Event).IsEqualTo(FileEventKind.Found);
    }

    [Test]
    public async Task The_editor_is_told_whose_choices_a_member_has()
    {
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly);

        var found = registry.ChoicesOf(["Event"]).Single();
        await Assert.That(found.Member).IsEqualTo("FileEvent.Event");
        await Assert.That(Wait.Join(found.Choices)).IsEqualTo("found,created,changed,deleted");
        await Assert.That(registry.ChoicesOf(["Created", "DayOfWeek"]).First().Choices).Contains("friday");
        await Assert.That(registry.ChoicesOf(["Path"])).IsEmpty();
    }
}

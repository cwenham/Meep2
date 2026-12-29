using System.Text.Json;
using Meep2.Meeplang;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Editing;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>Sets of choices a pipeline declares itself, with <c>choices</c> (enums.md, Q927 and Q930–Q933).</summary>
public class DeclaredChoiceTests
{
    private const string Stage = "choices Stage = draft, 'in review', final";

    private static readonly DeclaredChoices s_choices = new(
        Script.Parse(Stage + "\nchoices Step = plan, final").Choices.ToDictionary(c => c.Name, DeclaredChoices.Make));

    private static bool True(string condition, string json) =>
        new CompiledComputed<bool>(
            MeeplangParser.ParseExpression(condition, out _)!,
            new CompileScope(new Dictionary<string, ConstantValue>(), _ => null, _ => null, []) { Choices = s_choices },
            condition).Evaluate(new JsonMessage(JsonDocument.Parse(json).RootElement.Clone()));

    [Test]
    [Arguments("msg.stage == draft", "draft")]
    [Arguments("msg.stage == Stage.draft", "draft")]
    [Arguments("msg.stage != draft", "in review,final")]
    [Arguments("msg.stage < Stage.final", "draft,in review")]
    [Arguments("msg.stage >= Stage['in review']", "in review,final")]
    [Arguments("draft < msg.stage", "in review,final")]
    [Arguments("Stage[msg.stage] > draft", "in review,final")]
    [Arguments("Stage[msg.stage] >= 'in review'", "in review,final")]
    [Arguments("Stage[msg.stage] > Stage[msg.was]", "final")]
    public async Task Text_is_compared_in_the_order_the_choices_are_declared(string condition, string expected)
    {
        var passed = new[] { "draft", "in review", "final" }
            .Where(stage => True(condition, $$"""{"stage": "{{stage.ToUpperInvariant()}}", "was": "in review"}"""));

        await Assert.That(string.Join(',', passed)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("msg.stage < Stage.final")]
    [Arguments("Stage[msg.stage] == draft")]
    public async Task Text_that_names_none_equals_none_and_has_no_order(string condition)
    {
        const string Lost = """{"stage": "lost"}""";

        await Assert.That(True("msg.stage == draft", Lost)).IsFalse();
        await Assert.That(True("msg.stage != draft", Lost)).IsTrue();
        await Assert.That(() => True(condition, Lost))
            .Throws<EvaluationException>().WithMessageContaining("lost isn't one of Stage's choices: draft, in review, final.");
    }

    [Test]
    public async Task Nothing_stays_nothing()
    {
        await Assert.That(True("Stage[msg?.stage] == null", "{}")).IsTrue();
        await Assert.That(True("(msg?.stage ?? draft) == draft", "{}")).IsTrue();
        await Assert.That(() => True("Stage[msg.stage] == draft", """{"stage": 1}""")).Throws<EvaluationException>().WithMessageContaining("Stage[…] needs text");
    }

    [Test]
    [Arguments("choices Stage = draft, Draft", "Stage already has Draft, and case doesn't tell choices apart.")]
    [Arguments("choices Stage", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage =", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage = draft,", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage = draft final", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage = draft, in-review", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage = draft, 2", "Write choices in order, with a comma between them")]
    [Arguments("choices Stage = draft, not", "not means something else in Meeplang, so put it in quotes: 'not'.")]
    [Arguments("choices Stage = draft, \"{msg.x}\"", "A choice's name is plain text, with no values in it.")]
    [Arguments("choices Stage = draft, ''", "A choice's name is plain text, with no values in it.")]
    [Arguments("choices Stage = draft\nchoices Stage = final", "There's already a set of choices called Stage.")]
    [Arguments("choices Stage = draft\nconst Stage = 1", "There's already a set of choices called Stage.")]
    [Arguments("choices msg = draft", "msg is reserved, so it can't be a set of choices' name.")]
    [Arguments("defaults\n    choices Stage = draft", "'choices' goes at the left margin.")]
    [Arguments("Interval 1s\nchoices Stage = draft", "Choices go before the pipeline's modules.")]
    public async Task A_mistake_in_declaring_them_says_what_to_write(string text, string expected)
    {
        var run = await TestRun.Start(text + (text.StartsWith("Interval", StringComparison.Ordinal) ? "" : "\nInterval 1s\n    Sink"), run: false);

        await Assert.That(run.Result.Succeeded).IsFalse();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    [Arguments("msg == finl", "There's no constant called finl. Did you mean 'final'? If it's text, put it in quotes.")]
    [Arguments("msg == final", "final could be Stage's or Step's, so say which: Stage.final or Step.final.")]
    [Arguments("msg == Stage.finl", "finl isn't one of Stage's choices: draft, in review, final. Did you mean 'final'?")]
    [Arguments("msg == Stage['reviewed']", "reviewed isn't one of Stage's choices: draft, in review, final.")]
    [Arguments("msg.stage >= 'in review'", "In quotes, in review is text, so this would go by the alphabet. To go by Stage's order, write Stage['in review'].")]
    [Arguments("\"draft\" < msg.stage", "In quotes, draft is text, so this would go by the alphabet. To go by Stage's order, write Stage['draft'].")]
    [Arguments("msg == Stage", "Stage is a set of choices, so say which one, as in Stage.draft.")]
    [Arguments("msg.Created.DayOfWeek == Stage.draft", "Can't compare a DayOfWeek with a Stage.")]
    [Arguments("draft", "There's no constant called draft. For Stage's choice, write Stage.draft.")]
    public async Task A_mistake_in_using_one_is_found_at_load(string condition, string expected)
    {
        var scope = new CompileScope(new Dictionary<string, ConstantValue>(), _ => null, _ => null, []) { Choices = s_choices };

        var problem = Assert.Throws<BindException>(() =>
            ExpressionCompiler.Compile<bool>(MeeplangParser.ParseExpression(condition.Replace("msg ==", "msg.stage ==", StringComparison.Ordinal), out _)!, scope, condition.Contains("Created", StringComparison.Ordinal) ? typeof(Tick) : typeof(JsonMessage)));

        await Assert.That(problem.Message).IsEqualTo(expected);
    }

    // Each tick's step is step1, step2 and so on, as text.
    private const string Steps = "choices Step = step3, step1, step2\n";

    [Test]
    [Arguments("Where Step[\"step{msg.Count}\"] >= step1", "1 2")]
    [Arguments("Where \"step{msg.Count}\" == Step.step3", "3")]
    [Arguments("Where \"step{msg.Count}\" < Last", "1 3")]
    public async Task A_pipeline_uses_the_ones_it_declares(string where, string expected)
    {
        var run = await TestRun.Start(Steps + "const Last = Step.step2\nInterval 10ms count=3\n    " + where + "\n        Sink");

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(string.Join(' ', run.At("Sink").Cast<Tick>().Select(t => t.Count).Order())).IsEqualTo(expected);
    }

    [Test]
    public async Task They_come_with_an_included_file_and_work_in_a_template_beside_a_module_of_the_same_name()
    {
        using var folder = new TemporaryFolder();
        folder.Write("steps.meep", Steps + """
            template From(First)
                Where Step["step{msg.Count}"] >= First
                    Where Step["step{msg.Count}"] != Step.step2 as Step
                        Sink
            """);
        var file = folder.Write("main.meep", "#include \"steps.meep\"\nInterval 10ms count=3\n    From Step.step1");

        var run = await TestRun.Start(File.ReadAllText(file), path: file);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").Cast<Tick>().Single().Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_running_pipeline_takes_a_new_order_and_keeps_what_doesnt_change()
    {
        const string Rest = """
            Interval 5ms
                Where Step["step{msg.Count % 3 + 1}"] > step1
                    Sink
            """;
        await using var run = TestRun.BeginLive(Steps + Rest);
        await Wait.Until(() => run.Run.At("Sink").Count >= 3);
        await Assert.That(run.Run.At("Sink").Cast<Tick>().All(t => t.Count % 3 == 1)).IsTrue(); // only step2 comes after step1

        var same = await run.Pipeline.ChangeAsync(Steps + "\n" + Rest);
        await Assert.That(same.Report!.Unchanged.Select(m => m.Verb)).Contains("Where");
        var change = await run.Pipeline.ChangeAsync("choices Step = step1, step2, step3\n" + Rest);

        await Assert.That(change.Applied).IsTrue();
        await Wait.Until(() => run.Run.At("Sink").Cast<Tick>().Any(t => t.Count % 3 == 2));
    }

    [Test]
    public async Task The_same_declaration_is_the_same_type_and_shows_as_it_was_written()
    {
        var first = DeclaredChoices.Make(Script.Parse(Stage).Choices.Single());
        var again = DeclaredChoices.Make(Script.Parse("\n" + Stage).Choices.Single());
        var numbered = DeclaredChoices.Make(Script.Parse("choices Grade = '2', '1', value__").Choices.Single());

        await Assert.That(again).IsSameReferenceAs(first);
        await Assert.That(Wait.Join(Choices.Names(first))).IsEqualTo("draft,in review,final");
        await Assert.That(Enum.ToObject(first, 1).ToString()).IsEqualTo("in review");
        await Assert.That(Choices.TryRead(numbered, "1", out var one)).IsTrue(); // its name, not its number
        await Assert.That((int)one!).IsEqualTo(1);
        await Assert.That(Choices.TryRead(numbered, "2", out var two) && (int)two! == 0).IsTrue();
    }

    [Test]
    public async Task A_settings_file_doesnt_declare_any()
    {
        await Assert.That(() => MeeplangSettings.Read(Script.Parse(Stage)))
            .Throws<FormatException>().WithMessageContaining("A settings file doesn't declare choices.");
    }

    [Test]
    public async Task They_are_coloured_where_theyre_declared_and_used()
    {
        var tokens = Highlighter.Tokens(Script.Parse(Stage + "\nInterval 1s\n    Where msg.stage >= Stage.final"));

        string? At(int line, int column) => tokens.Where(t => t.Line == line && t.Column == column).Select(t => Highlighter.Types[t.Type]).SingleOrDefault();
        await Assert.That(At(1, 1)).IsEqualTo("keyword");
        await Assert.That(At(1, 9)).IsEqualTo("type");
        await Assert.That(At(1, 17)).IsEqualTo("variable");
        await Assert.That(At(1, 24)).IsEqualTo("string");
        await Assert.That(At(3, 24)).IsEqualTo("type");
    }
}

using System.Text.Json;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

public class ExpressionTests
{
    private static readonly Dictionary<string, Type> s_types = new()
    {
        ["Number"] = typeof(Number),
        ["Word"] = typeof(Word),
        ["ErrorMessage"] = typeof(ErrorMessage),
    };

    private static CompileScope Scope(Dictionary<string, ConstantValue>? constants = null, Func<string, FamTarget?>? fam = null) =>
        new(constants ?? [], fam ?? (_ => null), name => s_types.GetValueOrDefault(name), ["Source"]);

    private static CompiledComputed<T> Compile<T>(string text, CompileScope? scope = null)
    {
        var syntax = MeeplangParser.ParseExpression(text, out var diagnostics)
            ?? throw new InvalidOperationException(string.Join("; ", diagnostics));
        return new CompiledComputed<T>(syntax, scope ?? Scope(), text);
    }

    private static JsonMessage Json(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    [Test]
    public async Task Typed_members_and_comparisons_compile_against_the_message_type()
    {
        var below = Compile<bool>("msg.Value < 30");

        await Assert.That(below.Evaluate(new Number(7))).IsTrue();
        await Assert.That(below.Evaluate(new Number(70))).IsFalse();
    }

    [Test]
    public async Task Arithmetic_promotes_numbers_and_plus_joins_text()
    {
        await Assert.That(Compile<double>("msg.Value / 2.0 + 1").Evaluate(new Number(7))).IsEqualTo(4.5);
        await Assert.That(Compile<int>("msg.Value * 2 % 5").Evaluate(new Number(4))).IsEqualTo(3);
        await Assert.That(Compile<string>("\"n=\" + msg.Value").Evaluate(new Number(4))).IsEqualTo("n=4");
    }

    [Test]
    public async Task Templates_format_values_with_dotnet_formats()
    {
        var message = new Number(7) { Created = new DateTime(2026, 11, 8, 9, 30, 0, DateTimeKind.Utc) };

        var text = Compile<string>("\"{msg.Value:000} on {msg.Created:yyyy-MM-dd}\"").Evaluate(message);

        await Assert.That(text).IsEqualTo("007 on 2026-11-08");
    }

    [Test]
    public async Task A_hole_takes_strings_in_escaped_double_quotes()
    {
        var departure = Json("""{ "route": { "name": "7" } }""");

        var text = Compile<string>("""
            "{msg.route.name == \"7\"} {\"No. {msg.route.name}\"} {'say \"hi\"'} {msg.route.name + \"a\\b\"}"
            """).Evaluate(departure);

        await Assert.That(text).IsEqualTo("""True No. 7 say "hi" 7a\b""");
    }

    [Test]
    public async Task A_hole_after_an_escaped_string_reports_problems_where_they_are()
    {
        var syntax = MeeplangParser.ParseExpression("""
            "{\"a\" + }"
            """, out var diagnostics);

        await Assert.That(syntax).IsNull();
        await Assert.That(diagnostics[0].Span.Column).IsEqualTo(11); // the }
    }

    [Test]
    public async Task A_duration_with_colons_in_a_hole_is_a_duration_not_a_format()
    {
        var message = new Number(7);

        await Assert.That(Compile<string>("\"{00:00:05} {(00:00:05)} {1h + 00:30:00} {1.00:00:00}\"").Evaluate(message)).IsEqualTo("5s 5s 1h30m 1d");
        await Assert.That(Compile<string>("\"{msg.Value:000} {msg.Value + 1:00}\"").Evaluate(message)).IsEqualTo("007 08");
    }

    [Test]
    public async Task Durations_are_written_as_Meeplang_writes_them_unless_given_a_format()
    {
        var text = Compile<string>("""
            "{90s} {1500ms} {-5s} {0s} {90s:hh\:mm\:ss}"
            """).Evaluate(new Number(1));

        await Assert.That(text).IsEqualTo("1m30s 1s500ms -5s 0s 00:01:30");
        await Assert.That(Compile<string>("\"took \" + 2m").Evaluate(new Number(1))).IsEqualTo("took 2m");
    }

    [Test]
    public async Task Strings_take_escapes_for_control_characters()
    {
        var text = Compile<string>("""
            "a\tb\0c\u0003d\u00e9 C:\data \uzzzz"
            """).Evaluate(new Number(1));

        await Assert.That(text).IsEqualTo("a\tb\0c\u0003d\u00e9 C:\\data \\uzzzz");
    }

    [Test]
    public async Task Logic_and_type_tests_work()
    {
        var condition = Compile<bool>("msg is Number and not (msg.Value == 3 or msg.Value > 10)");

        await Assert.That(condition.Evaluate(new Number(2))).IsTrue();
        await Assert.That(condition.Evaluate(new Number(3))).IsFalse();
        await Assert.That(Compile<bool>("msg is not Word").Evaluate(new Number(1))).IsTrue();
    }

    [Test]
    public async Task Methods_can_be_called_on_typed_values()
    {
        var error = new ErrorMessage { Error = "boom: connection reset" };

        await Assert.That(Compile<bool>("msg.Error.Contains(\"reset\")").Evaluate(error)).IsTrue();
        await Assert.That(Compile<string>("msg.Error.ToUpperInvariant()").Evaluate(error)).IsEqualTo("BOOM: CONNECTION RESET");
    }

    [Test]
    public async Task Constants_are_built_into_expressions()
    {
        var scope = Scope(new Dictionary<string, ConstantValue> { ["Limit"] = new(10, typeof(int)), ["Api"] = new("https://x", typeof(string)) });

        await Assert.That(Compile<bool>("msg.Value > Limit", scope).Evaluate(new Number(11))).IsTrue();
        await Assert.That(Compile<string>("\"{Api}/{msg.Value}\"", scope).Evaluate(new Number(5))).IsEqualTo("https://x/5");
    }

    [Test]
    public async Task A_misspelled_member_doesnt_apply_and_suggests_the_right_one()
    {
        var expression = Compile<bool>("msg.Valeu < 30");

        await Assert.That(expression.AppliesTo(typeof(Number))).IsFalse();
        await Assert.That(expression.ProblemWith(typeof(Number))!.Message).IsEqualTo("Number has no 'Valeu'. Did you mean 'Value'?");
    }

    [Test]
    public async Task Comparing_a_number_with_text_is_caught_before_running()
    {
        var expression = Compile<bool>("msg.Value == \"30\"");

        await Assert.That(expression.ProblemWith(typeof(Number))!.Message).IsEqualTo("Can't compare a whole number with text.");
    }

    [Test]
    public async Task An_expression_only_applies_to_types_it_fits()
    {
        var expression = Compile<bool>("msg.Value < 3");

        await Assert.That(expression.AppliesTo(typeof(Number))).IsTrue();
        await Assert.That(expression.AppliesTo(typeof(Word))).IsFalse();
        await Assert.That(expression.AppliesTo(typeof(ErrorMessage))).IsFalse();
    }

    [Test]
    public async Task Json_members_are_read_when_each_message_arrives()
    {
        var departure = Json("""{ "route": { "name": "7" }, "minutesAway": 12, "stops": ["Hove", "Brighton"], "late": true }""");

        await Assert.That(Compile<bool>("msg.minutesAway < 30").Evaluate(departure)).IsTrue();
        await Assert.That(Compile<string>("\"{msg.route.name} in {msg.minutesAway} min\"").Evaluate(departure)).IsEqualTo("7 in 12 min");
        await Assert.That(Compile<string>("msg.stops[1]").Evaluate(departure)).IsEqualTo("Brighton");
        await Assert.That(Compile<bool>("msg.late and msg.route.name == \"7\"").Evaluate(departure)).IsTrue();
        await Assert.That(Compile<double>("msg.minutesAway * 1.5").Evaluate(departure)).IsEqualTo(18.0);
    }

    [Test]
    public async Task A_missing_json_member_fails_when_the_message_arrives()
    {
        var expression = Compile<bool>("msg.minutesAway < 30");

        await Assert.That(expression.AppliesTo(typeof(JsonMessage))).IsTrue();
        await Assert.That(() => expression.Evaluate(Json("""{ "route": "7" }""")))
            .Throws<EvaluationException>()
            .WithMessage("Couldn't work out msg.minutesAway < 30: There's no 'minutesAway' in this JsonMessage.");
    }

    [Test]
    public async Task Null_conditional_members_read_null_where_json_has_none()
    {
        var departure = Json("""{ "route": { "name": "7" }, "minutesAway": 12 }""");
        var bare = Json("""{ "route": null }""");

        await Assert.That(Compile<string>("\"{msg?.minutesAway}|{msg.route?.name ?? 'unknown'}\"").Evaluate(departure)).IsEqualTo("12|7");
        await Assert.That(Compile<string>("\"{msg?.minutesAway}|{msg.route?.name ?? 'unknown'}\"").Evaluate(bare)).IsEqualTo("|unknown");
        await Assert.That(Compile<string>("msg?.missing?.deeper ?? 'none'").Evaluate(bare)).IsEqualTo("none");
        await Assert.That(Compile<string>("\"[{msg.route?.ToString().Length}]\"").Evaluate(bare)).IsEqualTo("[]");
    }

    [Test]
    public async Task Coalescing_binds_tighter_than_comparisons()
    {
        var bare = Json("{}");

        await Assert.That(Compile<bool>("msg?.minutesAway ?? 0 < 30").Evaluate(bare)).IsTrue();
        await Assert.That(Compile<bool>("msg?.minutesAway ?? 99 < 30").Evaluate(bare)).IsFalse();
        await Assert.That(Compile<int>("msg?.a ?? msg?.b ?? 3").Evaluate(bare)).IsEqualTo(3);
        await Assert.That(ExpressionText.Of(MeeplangParser.ParseExpression("msg?.a ?? 1 < 2", out _)!)).IsEqualTo("(msg?.a ?? 1) < 2");
    }

    [Test]
    public async Task Ordering_against_null_is_false()
    {
        var bare = Json("{}");
        var error = new ErrorMessage { Error = "boom" };

        await Assert.That(Compile<bool>("msg?.minutesAway < 30").Evaluate(bare)).IsFalse();
        await Assert.That(Compile<bool>("msg?.minutesAway >= 30").Evaluate(bare)).IsFalse();
        await Assert.That(Compile<bool>("msg?.minutesAway == null").Evaluate(bare)).IsTrue();
        await Assert.That(Compile<bool>("msg.Exception?.HResult > 3").Evaluate(error)).IsFalse();
        await Assert.That(Compile<bool>("msg.Value < 'b'").Evaluate(new Word(null!))).IsFalse();
        await Assert.That(Compile<bool>("msg.Value < 'b'").Evaluate(new Word("a"))).IsTrue();
        await Assert.That(() => Compile<bool>("msg?.minutesAway < 'x'").Evaluate(Json("""{ "minutesAway": 3 }""")))
            .Throws<EvaluationException>();
    }

    [Test]
    public async Task Null_conditional_reads_on_typed_values_skip_what_follows_a_null()
    {
        var error = new ErrorMessage { Error = "boom" };
        var withException = error with { Exception = new InvalidOperationException("inner") };

        await Assert.That(Compile<int>("msg.Exception?.HResult ?? 0").Evaluate(error)).IsEqualTo(0);
        await Assert.That(Compile<string>("msg.Exception?.Message.ToUpperInvariant() ?? 'none'").Evaluate(error)).IsEqualTo("none");
        await Assert.That(Compile<string>("msg.Exception?.Message.ToUpperInvariant() ?? 'none'").Evaluate(withException)).IsEqualTo("INNER");
        await Assert.That(Compile<string>("msg.Error?.Replace('boom', 'bang')").Evaluate(error)).IsEqualTo("bang");
    }

    [Test]
    public async Task A_null_conditional_member_a_type_cant_have_is_still_a_mistake()
    {
        var expression = Compile<bool>("msg?.Valeu < 30");

        await Assert.That(expression.ProblemWith(typeof(Number))!.Message).IsEqualTo("Number has no 'Valeu'. Did you mean 'Value'?");
    }

    [Test]
    public async Task A_settled_type_test_cuts_off_the_side_never_reached()
    {
        var keepWords = Compile<bool>("msg is Word or msg.Value > 1");
        var dropWords = Compile<bool>("msg is Number and msg.Value > 1");

        await Assert.That(keepWords.AppliesTo(typeof(Word))).IsTrue();
        await Assert.That(keepWords.Evaluate(new Word("hi"))).IsTrue();
        await Assert.That(keepWords.Evaluate(new Number(2))).IsTrue();
        await Assert.That(keepWords.Evaluate(new Number(1))).IsFalse();
        await Assert.That(dropWords.AppliesTo(typeof(Word))).IsTrue();
        await Assert.That(dropWords.Evaluate(new Word("hi"))).IsFalse();
    }

    [Test]
    public async Task Fam_with_a_question_mark_is_null_without_the_ancestor()
    {
        var scope = Scope(fam: name => name == "Source" ? new FamTarget(typeof(Number)) : null);

        await Assert.That(Compile<int>("fam?.Source?.Value ?? 0", scope).Evaluate(new Number(5))).IsEqualTo(0);
    }

    [Test]
    public async Task Fam_finds_an_ancestor_and_knows_its_type()
    {
        var scope = Scope(fam: name => name == "Source" ? new FamTarget(typeof(Number)) : null);
        var source = new Number(42);
        source.EmittedBy = new ModuleInfo(1, "Numbers", "Source");
        var child = source with { Value = 1 };

        var expression = Compile<int>("fam.Source.Value + msg.Value", scope);

        await Assert.That(expression.Evaluate(child)).IsEqualTo(43);
    }

    [Test]
    public async Task Fam_with_an_unknown_module_suggests_one_that_exists()
    {
        var expression = Compile<int>("fam.Sorce.Value", Scope(fam: name => name == "Source" ? new FamTarget(typeof(Number)) : null));

        await Assert.That(expression.ProblemWith(typeof(Number))!.Message).IsEqualTo("There's no module called Sorce for fam to find. Did you mean 'Source'?");
    }

    [Test]
    public async Task Constant_expressions_are_worked_out_once_without_a_message()
    {
        var syntax = MeeplangParser.ParseExpression("\"https://example.com/\" + (2 * 21)", out _)!;

        var value = ExpressionCompiler.Evaluate(syntax, Scope());

        await Assert.That(value.Value).IsEqualTo("https://example.com/42");
        await Assert.That(ExpressionCompiler.UsesMessage(syntax)).IsFalse();
    }

    [Test]
    public async Task A_constant_cannot_use_msg()
    {
        var syntax = MeeplangParser.ParseExpression("msg.Value", out _)!;

        await Assert.That(() => ExpressionCompiler.Evaluate(syntax, Scope()))
            .Throws<BindException>()
            .WithMessage("msg is only there when a message arrives, so it can't be used here.");
    }
}

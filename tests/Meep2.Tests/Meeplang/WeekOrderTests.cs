using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Scheduling;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>A message about a day, which may also be known only as text, or not at all.</summary>
public sealed record Planned(DayOfWeek Day, DayOfWeek? Perhaps = null, string Text = "") : Message;

/// <summary>Days of the week are ordered from the day the pipeline's weeks start on, not from .NET's Sunday (enums.md, Q929).</summary>
public class WeekOrderTests
{
    private static CompileScope Scope(DayOfWeek start) =>
        new(new Dictionary<string, ConstantValue>(), _ => null, _ => null, []) { WeekStart = start };

    // The days a condition is true for, from Monday.
    private static string Days(string condition, DayOfWeek start)
    {
        var computed = new CompiledComputed<bool>(MeeplangParser.ParseExpression(condition, out _)!, Scope(start), condition);
        return string.Join(' ', Enum.GetValues<DayOfWeek>().OrderBy(d => Week.PlaceOf(d, DayOfWeek.Monday))
            .Where(d => computed.Evaluate(new Planned(d, d, d.ToString().ToLowerInvariant())))
            .Select(d => d.ToString()[..3]));
    }

    [Test]
    [Arguments("{0} < friday", "Mon Tue Wed Thu", "Mon Tue Wed Thu Sun")]
    [Arguments("{0} <= friday", "Mon Tue Wed Thu Fri", "Mon Tue Wed Thu Fri Sun")]
    [Arguments("{0} > friday", "Sat Sun", "Sat")]
    [Arguments("{0} >= saturday", "Sat Sun", "Sat")]
    [Arguments("saturday <= {0}", "Sat Sun", "Sat")]
    [Arguments("{0} < monday", "", "Sun")]
    [Arguments("{0} > sunday", "", "Mon Tue Wed Thu Fri Sat")]
    [Arguments("{0} >= monday and {0} <= friday", "Mon Tue Wed Thu Fri", "Mon Tue Wed Thu Fri")]
    [Arguments("{0} == sunday", "Sun", "Sun")]
    [Arguments("{0} != sunday", "Mon Tue Wed Thu Fri Sat", "Mon Tue Wed Thu Fri Sat")]
    public async Task Days_are_ordered_from_the_start_of_the_week(string condition, string fromMonday, string fromSunday)
    {
        // As a day, one that may be null, and one compared with text that arrives with the message.
        foreach (var day in new[] { "msg.Day", "msg.Perhaps" })
        {
            var written = string.Format(System.Globalization.CultureInfo.InvariantCulture, condition, day);
            await Assert.That(Days(written, DayOfWeek.Monday)).IsEqualTo(fromMonday);
            await Assert.That(Days(written, DayOfWeek.Sunday)).IsEqualTo(fromSunday);
        }
    }

    [Test]
    public async Task Text_that_arrives_and_any_other_start_are_ordered_the_same_way()
    {
        bool True(string condition, DayOfWeek day, string text, DayOfWeek start) =>
            new CompiledComputed<bool>(MeeplangParser.ParseExpression(condition, out _)!, Scope(start), condition).Evaluate(new Planned(day, Text: text));

        await Assert.That(True("msg.Day > msg.Text", DayOfWeek.Sunday, "saturday", DayOfWeek.Monday)).IsTrue();
        await Assert.That(True("msg.Day > msg.Text", DayOfWeek.Sunday, "saturday", DayOfWeek.Sunday)).IsFalse();
        await Assert.That(Days("msg.Day < monday", DayOfWeek.Saturday)).IsEqualTo("Sat Sun");
        await Assert.That(Scope(DayOfWeek.Saturday).ForItems().WeekStart).IsEqualTo(DayOfWeek.Saturday);
    }

    [Test]
    [Arguments(DayOfWeek.Monday, "monday, tuesday, wednesday, thursday, friday, saturday, sunday")]
    [Arguments(DayOfWeek.Sunday, "sunday, monday, tuesday, wednesday, thursday, friday, saturday")]
    public async Task A_misspelt_day_lists_them_in_the_weeks_order(DayOfWeek start, string listed)
    {
        var problem = Assert.Throws<BindException>(() =>
            ExpressionCompiler.Compile<bool>(MeeplangParser.ParseExpression("msg.Day == mnday", out _)!, Scope(start), typeof(Planned)));

        await Assert.That(problem.Message).IsEqualTo($"mnday isn't one of DayOfWeek's choices: {listed}. Did you mean 'monday'?");
    }

    // Seven ticks, a day apart from each other, so there's one for each day of the week.
    private const string Week7 = "Interval 10ms count=7\n    Where msg.Created.AddDays(msg.Count).DayOfWeek < friday\n        Sink";

    [Test]
    [Arguments("", "Monday Thursday Tuesday Wednesday")]
    [Arguments("defaults\n    week-start = monday\n", "Monday Thursday Tuesday Wednesday")]
    [Arguments("defaults\n    week-start = sunday\n", "Monday Sunday Thursday Tuesday Wednesday")]
    public async Task A_pipeline_orders_days_from_its_week_start(string defaults, string expected)
    {
        var run = await TestRun.Start(defaults + Week7);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(string.Join(' ', run.At("Sink").Cast<Tick>().Select(DayOf).Order(StringComparer.Ordinal))).IsEqualTo(expected);
    }

    private static string DayOf(Tick tick) => tick.Created.AddDays(tick.Count).DayOfWeek.ToString();

    [Test]
    public async Task A_running_pipeline_takes_a_new_week_start()
    {
        const string Text = """
            Interval 5ms
                Where msg.Created.AddDays(msg.Count).DayOfWeek < friday
                    Sink
            """;
        await using var run = TestRun.BeginLive(Text);
        await Wait.Until(() => run.Run.At("Sink").Count >= 8);
        await Assert.That(run.Run.At("Sink").Cast<Tick>().Select(DayOf)).DoesNotContain("Sunday");

        var change = await run.Pipeline.ChangeAsync("defaults\n    week-start = sunday\n" + Text);

        await Assert.That(change.Applied).IsTrue();
        await Assert.That(change.Report!.Unchanged.Select(m => m.Verb)).DoesNotContain("Interval"); // its schedule may count weeks
        await Wait.Until(() => run.Run.At("Sink").Cast<Tick>().Any(t => DayOf(t) == "Sunday"));
    }

    [Test]
    public async Task A_taps_condition_takes_the_pipelines_week_start()
    {
        var sunday = new Planned(DayOfWeek.Sunday);

        await Assert.That(MessageCondition.Parse("msg.Day < friday").Matches(sunday)).IsFalse();
        await Assert.That(MessageCondition.Parse("msg.Day < friday", weekStart: DayOfWeek.Sunday).Matches(sunday)).IsTrue();
    }
}

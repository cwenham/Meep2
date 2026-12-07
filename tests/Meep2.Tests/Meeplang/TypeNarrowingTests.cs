using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>
/// A filter's tests of msg's type, as in <c>Where msg is JsonMessage</c>, narrow which types the loader counts as
/// reaching the modules under it (Q479).
/// </summary>
public class TypeNarrowingTests
{
    [Test]
    public async Task Where_msg_is_a_type_keeps_other_types_from_the_modules_under_it()
    {
        // From the cookbook: a timer's Tick and a file's JSON both reach Extract, and Where keeps the Tick out.
        using var folder = new TemporaryFolder();
        var file = folder.Write("people.json", """{ "people": [{ "name": "Ada" }, { "name": "Grace" }] }""");
        var run = await TestRun.Start($"""
            + Interval 10ms count=2
            + Read "{file}"
                  Extract "$.people[*]"
            Where msg is JsonMessage
                Extract "$.name"
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(Wait.Join(run.At("Sink").Cast<JsonMessage>().Select(m => m.Value.GetString()).Order())).IsEqualTo("Ada,Grace");
    }

    [Test]
    [Arguments("Where msg is Shape\n    Area")]
    [Arguments("Where msg is Square or msg is Circle\n    Area")]
    [Arguments("Where not (msg is not Shape)\n    Area")]
    [Arguments("Where msg is Shape and msg is not Circle\n    Corners")]
    [Arguments("Where msg is IHasCorners\n    Corners")]
    [Arguments("Where msg is IHasCorners and msg.Corners > 2\n    Corners")]
    [Arguments("Where msg is not Tick and msg is not Number and msg is not Circle\n    Corners")]
    [Arguments("Where msg is Square\n    Where msg.Side > 1\n        Corners")]
    public async Task Types_a_filter_rules_out_no_longer_reach_the_modules_under_it(string filter)
    {
        var run = await TestRun.Start("+ Interval 1s\n+ Numbers 2\n+ Shapes\n" + filter, run: false);

        await Assert.That(run.Diagnostics).IsEqualTo("");
    }

    [Test]
    [Arguments("Where msg is Shape\n    Corners", "Circle can reach Corners, but Corners doesn't take it.")]
    [Arguments("Where msg is not Tick\n    Area", "Number can reach Area, but Area doesn't take it.")]
    [Arguments("Where msg is Shape or msg.Count > 0\n    Area", "Tick can reach Area, but Area doesn't take it.")]
    [Arguments("Where msg is Square or msg is Number\n    Corners", "Number can reach Corners, but Corners doesn't take it.")]
    [Arguments("Where not (msg is Tick and msg.Count > 1)\n    Area", "Tick can reach Area, but Area doesn't take it.")]
    public async Task Types_that_still_get_through_are_still_refused(string filter, string expected)
    {
        var run = await TestRun.Start("+ Interval 1s\n+ Numbers 2\n+ Shapes\n" + filter, run: false);

        await Assert.That(run.Result.Succeeded).IsFalse();
        await Assert.That(run.Diagnostics).Contains(expected);
    }

    [Test]
    public async Task The_refusal_suggests_a_Where_that_keeps_the_type_out()
    {
        var one = await TestRun.Start("+ Interval 1s\n+ Shapes\nCorners", run: false);
        var several = await TestRun.Start("+ Interval 1s\n+ Shapes\nArea\n    Where msg is not Circle\n        Corners", run: false);

        await Assert.That(one.Diagnostics).Contains(
            "Tick can reach Corners, but Corners doesn't take it. Put Where msg is Square above Corners to keep it out, or add @bypass to let it go past.");
        await Assert.That(several.Diagnostics).Contains(
            "Tick can reach Area, but Area doesn't take it. Put Where msg is not Tick above Area to keep it out, or add @bypass to let it go past.");
    }

    [Test]
    public async Task A_base_type_narrows_to_a_type_made_from_it_but_not_to_an_interface()
    {
        // Outlines only says it emits shapes. Any of them might be a Square, so msg is Square narrows them to one; but
        // a shape with corners is a type nobody named, so msg is IHasCorners can't narrow them, and they stay shapes.
        var square = await TestRun.Start("Outlines\n    Where msg is Square\n        Corners", run: false);
        var corners = await TestRun.Start("Outlines\n    Where msg is IHasCorners\n        Corners", run: false);

        await Assert.That(square.Diagnostics).IsEqualTo("");
        await Assert.That(corners.Diagnostics).Contains("Corners takes IHasCorners, but only Shape can reach it");
    }

    [Test]
    public async Task A_filter_narrows_what_a_module_that_doesnt_say_what_it_emits_lets_through()
    {
        // Sink says nothing of what it emits, so anything might come out of it; after msg is Shape, only shapes can.
        var run = await TestRun.Start("""
            Interval 1s
                Sink as First
                    Where msg is Shape
                        Area
            """, run: false);

        await Assert.That(run.Result.Succeeded).IsTrue();
        await Assert.That(run.Diagnostics).DoesNotContain("Area");
    }

    [Test]
    public async Task Only_what_the_filter_lets_through_arrives()
    {
        var run = await TestRun.Start("""
            + Interval 10ms count=2
            + Shapes
            Where msg is IHasCorners
                Corners
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").Cast<Square>().Single().Side).IsEqualTo(4);
    }

    [Test]
    public async Task Bypass_that_a_filter_has_made_unneeded_gets_a_warning()
    {
        var run = await TestRun.Start("""
            + Interval 1s
            + Shapes
            Where msg is Shape
                Area @bypass
            """, run: false);

        await Assert.That(run.Result.Succeeded).IsTrue();
        await Assert.That(run.Diagnostics).IsEqualTo(
            "test.meep(4,10): warning: Area takes every type that can reach it, so @bypass does nothing here. Take it off, so that a type Area doesn't take is reported if one can reach it later.");
    }

    [Test]
    public async Task Bypass_that_lets_a_type_past_gets_no_warning()
    {
        var run = await TestRun.Start("""
            + Interval 1s
            + Shapes
            Where msg is not Circle
                Area @bypass
            """, run: false);

        await Assert.That(run.Diagnostics).IsEqualTo("");
    }

    [Test]
    public async Task A_filter_that_rules_out_every_type_that_reaches_it_gets_a_warning()
    {
        var run = await TestRun.Start("""
            Interval 1s
                Where msg is Number
                    Sink
            """, run: false);

        await Assert.That(run.Result.Succeeded).IsTrue();
        await Assert.That(run.Diagnostics).IsEqualTo(
            "test.meep(2,5): warning: Where never lets anything through: msg is Number can't be true for Tick, the only type that can reach it.");
    }

    [Test]
    public async Task Errors_a_filter_lets_through_still_reach_the_modules_under_it()
    {
        // Boom's error goes into Where with the other Interval's Ticks, and msg is ErrorMessage lets only it through.
        var run = await TestRun.Start("""
            + Interval 10ms count=2
            + Interval 10ms count=1
                  Boom
            Where msg is ErrorMessage
                Sink
            """);

        await Assert.That(run.Result.Succeeded).IsTrue();
        await Assert.That(run.At("Sink").Count).IsEqualTo(1);
        await Assert.That(run.At("Sink").All(m => m is ErrorMessage)).IsTrue();
    }
}

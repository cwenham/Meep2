using Meep2.Meeplang.Editing;
using Meep2.Tests.Support;

namespace Meep2.Tests.Machines;

/// <summary>How machine blocks are coloured (<c>meep lsp</c>'s semantic tokens).</summary>
public class MachineColourTests
{
    // A line's tokens, as "text:type" or "text:type.modifier".
    private static List<string> Line(string text, int line)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        return
        [
            .. Highlighter.Tokens(Script.Parse(text)).Where(t => t.Line == line).Select(t =>
                lines[line - 1].Substring(t.Column - 1, t.Length) + ":" + Highlighter.Types[t.Type]
                + string.Concat(Highlighter.Modifiers.Where((_, bit) => (t.Modifiers & (1 << bit)) != 0).Select(m => "." + m))),
        ];
    }

    private const string Lamp = """
        machine Lamp // the hall's
            unhandled error
            start off
            off
                on "push" -> on // up
                on msg.Level > 2 and msg is TextMessage -> on:bright
            on
                remember
                entry Light level=msg.Level colour="warm {msg.Hue}"
                exit Dim
                bright
                    script = lua:
                        -- on "push" -> off
                        return "off"
                    to off, "very dim"
                "very dim"
                    script = lua'return "off"'
        Interval 1s
            Change Lamp name="hall"
        """;

    [Test]
    public async Task A_machines_first_line_names_it()
    {
        await Assert.That(Line(Lamp, 1)).IsEquivalentTo(["machine:keyword", "Lamp:type.declaration", "// the hall's:comment"]);
    }

    [Test]
    public async Task States_are_told_apart_where_theyre_declared_and_where_theyre_named()
    {
        await Assert.That(Line(Lamp, 3)).IsEquivalentTo(["start:keyword", "off:variable"]);
        await Assert.That(Line(Lamp, 4)).IsEquivalentTo(["off:variable.declaration"]);
        await Assert.That(Line(Lamp, 7)).IsEquivalentTo(["on:variable.declaration"]); // a state, though on is a keyword too
        await Assert.That(Line(Lamp, 11)).IsEquivalentTo(["bright:variable.declaration"]);
    }

    [Test]
    public async Task Moves_have_their_condition_and_where_they_go()
    {
        await Assert.That(Line(Lamp, 5)).IsEquivalentTo(["on:keyword", "\"push\":string", "->:operator", "on:variable", "// up:comment"]);
        await Assert.That(Line(Lamp, 6)).IsEquivalentTo(
        [
            "on:keyword", "msg:variable.readonly.defaultLibrary", "Level:property", ">:operator", "2:number", "and:keyword",
            "msg:variable.readonly.defaultLibrary", "is:keyword", "TextMessage:type", "->:operator", "on:bright:variable",
        ]);
    }

    [Test]
    public async Task Actions_and_the_other_keywords_are_coloured()
    {
        await Assert.That(Line(Lamp, 2)).IsEquivalentTo(["unhandled:keyword", "error:keyword"]);
        await Assert.That(Line(Lamp, 8)).IsEquivalentTo(["remember:keyword"]);
        await Assert.That(Line(Lamp, 9)).IsEquivalentTo(
        [
            "entry:keyword", "Light:function", "level:parameter", "=:operator", "msg:variable.readonly.defaultLibrary", "Level:property",
            "colour:parameter", "=:operator", "\"warm {:string", "msg:variable.readonly.defaultLibrary", ".:string", "Hue:property", "}\":string",
        ]);
        await Assert.That(Line(Lamp, 10)).IsEquivalentTo(["exit:keyword", "Dim:function"]);
    }

    [Test]
    public async Task A_states_script_is_marked_and_its_lines_left_alone()
    {
        await Assert.That(Line(Lamp, 12)).IsEquivalentTo(["script:keyword", "=:operator", "lua:keyword"]);
        await Assert.That(Line(Lamp, 13)).IsEmpty();
        await Assert.That(Line(Lamp, 14)).IsEmpty();
        await Assert.That(Line(Lamp, 15)).Contains("to:keyword");
        await Assert.That(Line(Lamp, 15)).Contains("off:variable");
        await Assert.That(Line(Lamp, 17)).Contains("lua:keyword");
    }

    [Test]
    public async Task What_follows_a_machine_is_coloured_as_before()
    {
        await Assert.That(Line(Lamp, 18)).IsEquivalentTo(["Interval:function", "1s:number"]);
        await Assert.That(Line(Lamp, 19)).Contains("Change:function");
    }

    [Test]
    public async Task Lines_that_dont_parse_keep_their_keywords_and_a_script_in_no_known_language_is_still_left_alone()
    {
        const string Broken = """
            machine Door
                shut
                    on "push" ->
                    entry
                    on "kick" -> open
                    script = python:
                        on = 1
                open
            """;
        await Assert.That(Line(Broken, 3)).Contains("on:keyword");
        await Assert.That(Line(Broken, 4)).IsEquivalentTo(["entry:variable.declaration"]); // alone, it's a state
        await Assert.That(Line(Broken, 5)).Contains("open:variable");
        await Assert.That(Line(Broken, 7)).IsEmpty();
        await Assert.That(Line(Broken, 8)).IsEquivalentTo(["open:variable.declaration"]);
    }

    [Test]
    public async Task Machine_is_a_keyword_as_it_is_typed_but_not_elsewhere()
    {
        await Assert.That(Line("machine Lamp", 1)).Contains("machine:keyword");
        await Assert.That(Line("Interval 1s\n    WriteLine msg.machine", 2)).Contains("machine:property");
    }
}

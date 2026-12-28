using System.Text;
using System.Text.Json;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Extract's ways of reading text: JSON, split, regex, CSV and XPath (extract.md, Q654–Q665).</summary>
public class ExtractTests
{
    // Runs Prose with a text, then the lines under it, indented one step below Prose.
    private static Task<TestRun> Run(string text, string lines, TimeSpan? limit = null) =>
        TestRun.Start($"Prose \"{ProseSource.Hold(text)}\"\n" + string.Join('\n', lines.Split('\n').Select(line => "    " + line)), limit: limit);

    private static IReadOnlyList<T> At<T>(TestRun run) => [.. run.At("Sink").OfType<T>()];

    // Errors that reached a module, as Sink takes them, or reached none.
    private static string Errors(TestRun run) =>
        string.Join("\n", run.Received.Select(r => r.Message).OfType<ErrorMessage>().Concat(run.Unhandled).Select(e => e.Error));

    // Choosing the way of reading (Q654)

    [Test]
    public async Task A_JSONPath_still_reads_JSON()
    {
        var run = await Run("""{"items":[1,2,3]}""", "Extract \"$.items[*]\"\n    Sink");

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(At<JsonMessage>(run).Select(m => m.Text)).IsEquivalentTo(new[] { "1", "2", "3" });
    }

    [Test]
    public async Task Extract_with_no_way_of_reading_says_how_its_written()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("Extract takes one of a JSONPath, split=, regex=, xpath= or csv=");
    }

    [Test]
    public async Task Extract_with_two_ways_of_reading_says_how_its_written()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract split=\",\" regex='x'\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("Extract takes one of a JSONPath, split=, regex=, xpath= or csv=");
    }

    [Test]
    public async Task A_mistake_in_one_way_is_reported_by_that_way()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract split=\",\" skip-empty=\"maybe\"\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("Expected true or false");
        await Assert.That(run.Diagnostics).DoesNotContain("takes one of");
    }

    [Test]
    public async Task Each_way_can_be_named_too()
    {
        var run = await Run("a,b", "Extract.Split split=\",\"\n    Sink");

        await Assert.That(At<TextPart>(run).Select(p => p.Text)).IsEquivalentTo(new[] { "a", "b" });
    }

    // Split (Q655)

    [Test]
    public async Task Split_lines_splits_at_any_line_end()
    {
        var run = await Run("one\r\ntwo\nthree\rfour\n", "Extract split=lines\n    Sink");

        var parts = At<TextPart>(run);
        await Assert.That(parts.Select(p => p.Text)).IsEquivalentTo(new[] { "one", "two", "three", "four" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(parts.Select(p => p.Index)).IsEquivalentTo(new[] { 0L, 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Split_takes_a_separator_of_several_characters()
    {
        var run = await Run("a | b | c", "Extract split=\" | \"\n    Sink");

        await Assert.That(At<TextPart>(run).Select(p => p.Text)).IsEquivalentTo(new[] { "a", "b", "c" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Split_leaves_out_empty_pieces_unless_told_not_to()
    {
        var skipped = await Run("a,,b,", "Extract split=\",\"\n    Sink");
        var kept = await Run("a,,b,", "Extract split=\",\" skip-empty=false\n    Sink");

        await Assert.That(At<TextPart>(skipped).Select(p => p.Text)).IsEquivalentTo(new[] { "a", "b" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(At<TextPart>(kept).Select(p => p.Text)).IsEquivalentTo(new[] { "a", "", "b", "" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_line_end_at_the_very_end_makes_no_empty_piece()
    {
        var run = await Run("a\n\nb\n", "Extract split=lines skip-empty=false\n    Sink");

        await Assert.That(At<TextPart>(run).Select(p => p.Text)).IsEquivalentTo(new[] { "a", "", "b" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_text_without_a_separator_is_one_piece_and_an_empty_text_none()
    {
        var one = await Run("whole", "Extract split=\",\"\n    Sink");
        var none = await Run("", "Extract split=\",\"\n    Sink");

        await Assert.That(At<TextPart>(one).Select(p => p.Text)).IsEquivalentTo(new[] { "whole" });
        await Assert.That(At<TextPart>(none)).IsEmpty();
    }

    [Test]
    public async Task An_empty_separator_is_refused_at_load()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract split=\"\"\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("split= needs one or more characters");
    }

    [Test]
    public async Task A_piece_refers_to_the_text_it_came_from()
    {
        var text = "first\nsecond";
        var run = await Run(text, "Extract split=lines\n    Sink");

        var memory = ((IHasTextMemory)At<TextPart>(run)[1]).TextMemory;
        await Assert.That(System.Runtime.InteropServices.MemoryMarshal.TryGetString(memory, out var whole, out var start, out _)).IsTrue();
        await Assert.That(whole!.Length).IsEqualTo(text.Length);
        await Assert.That(start).IsEqualTo(6);
    }

    [Test]
    public async Task JSON_lines_are_split_then_read_as_JSON()
    {
        var run = await Run("{\"type\":\"user\",\"n\":1}\n{\"type\":\"tool\",\"n\":2}\n{\"type\":\"user\",\"n\":3}\n", """
            Extract split=lines
                Extract "$"
                    Where msg.type == "user"
                        Sink
            """);

        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(At<JsonMessage>(run).Select(m => m.Value.GetProperty("n").GetInt32())).IsEquivalentTo(new[] { 1, 3 });
    }

    // Regex (Q657–Q659)

    [Test]
    public async Task Regex_emits_each_match_with_its_groups()
    {
        var run = await Run("ERROR: disk full\nINFO: all good\nERROR: fan stopped", """
            Extract regex='(?m)^(?<level>\w+): (?<text>.*)$'
                Where msg.level == "ERROR"
                    Sink
            """);

        var matches = At<RegexMatch>(run);
        await Assert.That(run.Diagnostics).Contains("The group text in Extract's regex= has the same name as the match's own Text");
        await Assert.That(matches.Select(m => m.Index)).IsEquivalentTo(new[] { 0L, 2 });
        await Assert.That(matches[0].TryGetMember("text", out var group) ? group : null).IsEqualTo("disk full");
        await Assert.That(matches[1].TryGetElement(2, out group) ? group : null).IsEqualTo("fan stopped");
        await Assert.That(matches[1].Text).IsEqualTo("ERROR: fan stopped");
        await Assert.That(matches[1].Position).IsEqualTo(32);
    }

    [Test]
    public async Task Groups_are_read_by_name_ignoring_case_and_by_number()
    {
        var run = await Run("2026-12-13", """
            Extract regex='(?<Year>\d{4})-(\d\d)-(?<day>\d\d)'
                WriteLine "{msg.year}/{msg[1]}/{msg.DAY} from {msg[0]}"
            """);

        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("2026/12/13 from 2026-12-13");
    }

    [Test]
    public async Task A_group_that_didnt_take_part_is_null()
    {
        var run = await Run("sshd: hello", """
            Extract regex='(?<process>\w+)(\[(?<pid>\d+)\])?:'
                WriteLine "{msg.process} {msg.pid ?? 'none'}"
            """);

        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("sshd none");
    }

    [Test]
    public async Task Regex_on_a_piece_anchors_at_the_piece_not_the_whole_text()
    {
        var run = await Run("skip this\nkeep 42", """
            Extract split=lines
                Extract regex='^keep (?<n>\d+)$'
                    Sink
            """);

        var match = At<RegexMatch>(run).Single();
        await Assert.That(match.Position).IsEqualTo(0);
        await Assert.That(match.Text).IsEqualTo("keep 42");
    }

    [Test]
    public async Task A_regex_that_won_t_compile_is_refused_at_load()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract regex='(unclosed'\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("regex= isn't a regular expression .NET can read");
    }

    [Test]
    public async Task The_linear_engine_refuses_what_it_can_t_do_at_load()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract regex='(?<=a)b' engine=linear\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("can't use engine=linear");
    }

    [Test]
    public async Task A_regex_that_takes_too_long_gives_up_on_that_text()
    {
        var run = await Run(new string('a', 40) + "!", "Extract regex='^(a+)+$' timeout=50ms\n    Sink");

        await Assert.That(Errors(run)).Contains("took longer than its timeout");
        await Assert.That(At<RegexMatch>(run)).IsEmpty();
    }

    [Test]
    public async Task The_linear_engine_isnt_slowed_by_the_same_text()
    {
        var run = await Run(new string('a', 40) + "!", "Extract regex='^(a+)+$' timeout=50ms engine=linear\n    Sink");

        await Assert.That(Errors(run)).IsEqualTo("");
    }

    // .NET's linear engine loses matches when it's given a time limit of its own (dotnet/runtime#134653).
    [Test]
    [Arguments(120_000)] // a match after 100,000 characters without one
    [Arguments(99_996)]  // a match with the 100,000th character in the middle of it
    public async Task The_linear_engine_finds_every_match_in_a_long_text(int gap)
    {
        var spaces = new string(' ', gap);
        var run = await Run($"{spaces}10.1.2.3{spaces}10.4.5.6 ", "Extract regex='\\b10\\.\\d\\.\\d\\.\\d\\b' engine=linear timeout=60s\n    Sink");

        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(string.Join(" ", At<RegexMatch>(run).Select(m => $"{m.Position}:{m.Text}")))
            .IsEqualTo($"{gap}:10.1.2.3 {gap * 2 + 8}:10.4.5.6");
    }

    // Each search reads to the end of the text for a b before it settles for an a, so all of them together would take minutes.
    [Test]
    public async Task The_linear_engine_stops_between_matches_when_its_time_is_up()
    {
        var run = await Run(new string('a', 200_000), "Extract regex='.*b|a' timeout=50ms engine=linear\n    Sink");

        await Assert.That(Errors(run)).Contains("spent its timeout of 0.05 s");
        await Assert.That(At<RegexMatch>(run).Count).IsBetween(1, 199_999);
    }

    // CSV (Q662, Q663)

    [Test]
    public async Task CSV_rows_are_read_by_the_headers_names()
    {
        var run = await Run("Name,Zone,Station code\r\nBank,1,BNK\r\nEaling Broadway,3,EAL\r\n", """
            Extract csv=","
                Where msg.Zone == "1"
                    WriteLine "{msg.name} ({msg['Station code']}) row {msg.Index}"
            """);

        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("Bank (BNK) row 0");
    }

    [Test]
    public async Task Quoted_fields_hold_separators_quotes_and_line_ends()
    {
        var run = await Run("a,b\n\"x, y\",\"say \"\"hi\"\"\nthen go\"\nplain,\"\"\n", "Extract csv=\",\"\n    Sink");

        var rows = At<CsvRow>(run);
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(Field(rows[0], "a")).IsEqualTo("x, y");
        await Assert.That(Field(rows[0], "b")).IsEqualTo("say \"hi\"\nthen go");
        await Assert.That(Field(rows[1], "b")).IsEqualTo("");
        await Assert.That(rows[0].Text).IsEqualTo("\"x, y\",\"say \"\"hi\"\"\nthen go\"");
    }

    [Test]
    public async Task Without_a_header_fields_are_read_by_position()
    {
        var run = await Run("1\tone\tuno\n2\ttwo\tdos", """
            Extract csv="\t" header=false
                WriteLine "{msg[0]}={msg[2]}"
            """);

        await Assert.That(run.Output.ToString().Trim().ReplaceLineEndings("|")).IsEqualTo("1=uno|2=dos");
    }

    [Test]
    public async Task Short_rows_have_nulls_and_long_rows_extra_fields_by_position()
    {
        var run = await Run("a,b\n1\n1,2,3", "Extract csv=\",\"\n    Sink");

        var rows = At<CsvRow>(run);
        await Assert.That(rows[0].TryGetMember("b", out var missing) && missing is null).IsTrue();
        await Assert.That(rows[1].Count).IsEqualTo(3);
        await Assert.That(rows[1].TryGetElement(2, out var extra) ? extra : null).IsEqualTo("3");
    }

    [Test]
    public async Task A_name_used_twice_gets_a_number_and_an_empty_one_only_a_position()
    {
        var run = await Run("Name,Name,,x\nA,B,C,D", "Extract csv=\",\"\n    Sink");

        var row = At<CsvRow>(run).Single();
        await Assert.That(Field(row, "Name")).IsEqualTo("A");
        await Assert.That(Field(row, "Name 2")).IsEqualTo("B");
        await Assert.That(row.TryGetElement(2, out var empty) ? empty : null).IsEqualTo("C");
        await Assert.That(((IHasDynamicMembers)row).MemberNames).IsEquivalentTo(new[] { "Name", "Name 2", "x" });
    }

    [Test]
    public async Task A_quote_never_closed_is_an_error_naming_the_row()
    {
        var run = await Run("a\nok\n\"never closed\n", "Extract csv=\",\"\n    Sink");

        await Assert.That(At<CsvRow>(run).Count).IsEqualTo(1);
        await Assert.That(Errors(run)).Contains("in row 3");
    }

    [Test]
    public async Task A_byte_order_mark_isnt_part_of_the_first_name()
    {
        var run = await Run("﻿id,v\n7,x", "Extract csv=\",\"\n    WriteLine \"{msg.id}\"");

        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("7");
    }

    [Test]
    public async Task A_separator_of_more_than_one_character_is_refused()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract csv=\";;\"\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("csv= takes the one character between fields");
    }

    private static string? Field(CsvRow row, string name) => row.TryGetMember(name, out var value) ? (string?)value : "(missing)";

    // XPath (Q660, Q661)

    private const string Rss = """
        <rss version="2.0"><channel><title>News</title>
          <item><title>First</title><link>https://example.com/1</link></item>
          <item><title>Second</title><link>https://example.com/2</link><enclosure url="https://example.com/2.mp3"/></item>
        </channel></rss>
        """;

    [Test]
    public async Task XPath_emits_each_node_its_children_as_members()
    {
        var run = await Run(Rss, """
            Extract xpath="/rss/channel/item"
                WriteLine "{msg.Index}: {msg.title} at {msg.link}"
            """);

        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(run.Output.ToString().Trim().ReplaceLineEndings("|")).IsEqualTo("0: First at https://example.com/1|1: Second at https://example.com/2");
    }

    [Test]
    public async Task Attributes_are_read_by_at_and_their_name()
    {
        var run = await Run(Rss, """
            Extract xpath="//enclosure"
                WriteLine "{msg['@url']} {msg.Name}"
            """);

        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("https://example.com/2.mp3 enclosure");
    }

    [Test]
    public async Task A_query_that_gives_a_value_emits_it()
    {
        var run = await Run(Rss, "Extract xpath=\"count(//item)\"\n    Sink");

        await Assert.That(At<XmlNode>(run).Single().Value).IsEqualTo(2m);
    }

    private const string Atom = """
        <feed xmlns="http://www.w3.org/2005/Atom"><title>Feed</title>
          <entry><title>One</title></entry>
        </feed>
        """;

    [Test]
    public async Task Namespaces_give_prefixes_for_a_feed_in_one()
    {
        var run = await Run(Atom, """
            Extract xpath="/a:feed/a:entry" namespaces="a=http://www.w3.org/2005/Atom"
                WriteLine "{msg.title}"
            """);

        await Assert.That(Errors(run)).IsEqualTo("");
        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("One");
    }

    [Test]
    public async Task A_query_that_finds_nothing_in_a_namespace_says_how_to_reach_it()
    {
        var run = await Run(Atom, "Extract xpath=\"/feed/entry\"\n    Sink");

        await Assert.That(At<XmlNode>(run)).IsEmpty();
        await Assert.That(string.Join("\n", run.Notices)).Contains("namespaces=\"x=http://www.w3.org/2005/Atom\"");
    }

    [Test]
    public async Task A_DTD_is_refused()
    {
        var run = await Run("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><x>&e;</x>""", "Extract xpath=\"/x\"\n    Sink");

        await Assert.That(At<XmlNode>(run)).IsEmpty();
        await Assert.That(Errors(run)).Contains("it has a DTD, which Extract refuses");
    }

    [Test]
    public async Task A_query_that_won_t_compile_is_refused_at_load()
    {
        var run = await TestRun.Start("Prose \"x\"\n    Extract xpath=\"//[\"\n        Sink", run: false);

        await Assert.That(run.Diagnostics).Contains("xpath= isn't an XPath 1.0 query");
    }

    // from= (Q664)

    [Test]
    public async Task From_reads_a_member_instead_of_the_whole_text()
    {
        var run = await Run("Date,Amount\n2026-12-13,4\n2025-01-02,5", """
            Extract csv=","
                Extract regex='(?<year>\d{4})-(?<month>\d\d)' from=msg.Date
                    WriteLine "{msg.year} {msg.month}"
            """);

        await Assert.That(run.Output.ToString().Trim().ReplaceLineEndings("|")).IsEqualTo("2026 12|2025 01");
    }

    [Test]
    public async Task From_hands_JSON_to_a_JSONPath_as_it_is()
    {
        var run = await Run("""{"body":{"items":["a","b"]}}""", """
            Extract "$"
                Extract "$.items[*]" from=msg.body
                    Sink
            """);

        await Assert.That(At<JsonMessage>(run).Select(m => m.Text)).IsEquivalentTo(new[] { "a", "b" });
    }

    // Recordings

    [Test]
    public async Task What_Extract_emits_reads_back_from_a_recording()
    {
        var regex = new System.Text.RegularExpressions.Regex(@"(?<word>\w+)(!)?");
        const string said = "say hello!";
        var match = regex.Match(said).NextMatch();
        var rows = new CsvReader("a,b\n1,\"x\"\"y\"".AsMemory(), ',', '"');
        rows.TryRead(out _, out var header);
        rows.TryRead(out var row, out var fields);
        var document = new System.Xml.XPath.XPathDocument(new StringReader("<item id=\"7\"><title>T</title></item>")).CreateNavigator();
        document.MoveToFirstChild();
        Message[] written =
        [
            Recordings.Emitted(TextPart.Of("one,two".AsMemory(4, 3), 1), Recordings.Module(1, "Extract")),
            Recordings.Emitted(new RegexMatch(said, match, new RegexGroupNames(regex), 1, 0), Recordings.Module(1, "Extract")),
            Recordings.Emitted(new CsvRow(row, fields, new CsvColumns([.. header.Select(h => h.ToString())]), 0), Recordings.Module(1, "Extract")),
            Recordings.Emitted(new XmlNode(document, 3), Recordings.Module(1, "Extract")),
            Recordings.Emitted(new XmlNode(2.0), Recordings.Module(1, "Extract")),
        ];

        var read = Recordings.RoundTrip(written).Select(r => r.Message).ToList();

        var part = (TextPart)read[0];
        await Assert.That((part.Text, part.Index)).IsEqualTo(("two", 1L));
        var regexMatch = (RegexMatch)read[1];
        await Assert.That((regexMatch.Text, regexMatch.Index, regexMatch.Position)).IsEqualTo(("hello!", 1L, 4));
        await Assert.That(regexMatch.TryGetMember("WORD", out var word) ? word : null).IsEqualTo("hello");
        await Assert.That(regexMatch.TryGetElement(1, out var bang) ? bang : null).IsEqualTo("!");
        var csv = (CsvRow)read[2];
        await Assert.That(csv.TryGetMember("b", out var b) ? b : null).IsEqualTo("x\"y");
        await Assert.That(csv.Text).IsEqualTo("1,\"x\"\"y\"");
        var node = (XmlNode)read[3];
        await Assert.That((node.Name, node.Index, node.Text)).IsEqualTo(("item", 3L, "T"));
        await Assert.That(node.TryGetMember("@id", out var id) ? id : null).IsEqualTo("7");
        await Assert.That(((XmlNode)read[4]).Value).IsEqualTo(2m);
    }

    // Waiting for room (Q665)

    [Test]
    public async Task Many_pieces_from_one_text_aren_t_dropped_by_a_slow_module()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 3000).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        // Each wait is long enough for Extract to fill the buffer many times over, if it didn't wait for room.
        var run = await Run(lines, "Extract split=lines\n    Dawdle every=10 @buffer=16\n        Sink");

        await Assert.That(At<TextPart>(run).Count).IsEqualTo(3000);
    }

    [Test]
    public async Task A_large_text_splits_quickly()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < 200_000; i++)
            builder.Append("{\"n\":").Append(i).Append(",\"text\":\"some words here to pad the line out a little\"}\n");
        var text = builder.ToString();
        // About 2 s alone. Reading the text from its start for each piece would take many minutes.
        var run = await Run(text, "Extract split=lines\n    Tally", limit: TimeSpan.FromSeconds(20));

        await Assert.That(Errors(run)).IsEqualTo("");
    }
}

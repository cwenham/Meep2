using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Scripting;

/// <summary>The Render verb: Liquid and Meeplang's holes, template files chosen for each message, escaping and limits (render.md).</summary>
public class RenderTests
{
    private static IReadOnlyList<Rendered> Rendered(TestRun run, string module = "Sink") => [.. run.At(module).OfType<Rendered>()];

    private static IReadOnlyList<string> Texts(TestRun run, string module = "Sink") => [.. Rendered(run, module).Select(r => r.Text)];

    private static string Error(TestRun run, string module = "Failed") => run.At(module).OfType<ErrorMessage>().First().Error;

    // A pipeline in a folder of its own, with template files beside it, loaded from its file.
    private static async Task<TestRun> StartIn(TemporaryFolder folder, string text, params (string Name, string Text)[] files)
    {
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(folder.Path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        var pipeline = Path.Combine(folder.Path, "pipeline.meep");
        File.WriteAllText(pipeline, text);
        return await TestRun.Start(text, path: pipeline);
    }

    [Test]
    public async Task A_liquid_template_on_the_line_reads_the_message_constants_and_nothing_for_what_isnt_there()
    {
        var run = await TestRun.Start("""
            const Greeting = "Hello"
            Numbers to=2
                Run lua'return { name = "n" .. msg.Value, tags = { "a", "b" } }'
                    Render liquid'{{ Greeting }}, {{ msg.name }}: {% for tag in msg.tags %}{{ tag }}{% endfor %} {{ msg.tags[0] }}{{ msg.missing }}.'
                        Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["Hello, n1: ab a.", "Hello, n2: ab a."]);
        await Assert.That(Rendered(run)[0].ContentType).IsEqualTo("text/plain");
    }

    [Test]
    public async Task Meeplang_holes_on_the_line_render_as_a_string_would()
    {
        var run = await TestRun.Start("""
            Numbers to=2
                Render meep'Number {msg.Value:00}'
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["Number 01", "Number 02"]);
    }

    [Test]
    public async Task A_template_written_under_the_line_can_span_lines()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Render type="text/markdown"
                    template = liquid:
                        # Number {{ msg.Value }}
                        {% if msg.Value == 1 %}one{% endif %}
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["# Number 1\none"]);
        await Assert.That(Rendered(run)[0].ContentType).IsEqualTo("text/markdown");
    }

    [Test]
    public async Task A_template_file_gives_its_media_type_and_renders_its_partials()
    {
        using var folder = new TemporaryFolder();
        var run = await StartIn(folder, """
            Numbers to=1
                Render "pages/report.html.liquid"
                    Sink
            """,
            ("pages/report.html.liquid", "<p>{% render \"parts/header\" %} {{ msg.Value }}</p>"),
            ("parts/header.liquid", "<b>Report</b>"));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["<p><b>Report</b> 1</p>"]);
        await Assert.That(Rendered(run)[0].ContentType).IsEqualTo("text/html");
    }

    [Test]
    public async Task A_name_with_holes_chooses_among_the_files_its_pattern_matched_at_load()
    {
        using var folder = new TemporaryFolder();
        var run = await StartIn(folder, """
            Numbers to=3
                Render "mail/{msg.Value}.txt.liquid"
                    Sink
                    Sink as Failed @errors
            """,
            ("mail/1.txt.liquid", "one"),
            ("mail/2.txt.liquid", "two"),
            ("mail/other/3.txt.liquid", "deeper"));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["one", "two"]);
        await Assert.That(Error(run)).Contains("mail/3.txt.liquid isn't one of the templates mail/*.txt.liquid matched");
    }

    [Test]
    public async Task A_name_must_stay_in_the_pipelines_folder_end_in_liquid_and_match_something()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "a.txt.liquid"), "a");

        async Task<string> Load(string line)
        {
            var path = Path.Combine(folder.Path, "pipeline.meep");
            var text = $"Numbers to=1\n    {line}";
            File.WriteAllText(path, text);
            return (await TestRun.Start(text, run: false, path: path)).Diagnostics;
        }

        await Assert.That(await Load("Render \"../a.txt.liquid\"")).Contains("climbs out of the pipeline's folder");
        await Assert.That(await Load("Render \"~/a.txt.liquid\"")).Contains("starts with ~");
        await Assert.That(await Load("Render \"/etc/a.txt.liquid\"")).Contains("it's absolute");
        await Assert.That(await Load("Render \"{msg.Value}\"")).Contains("has to end in .liquid");
        await Assert.That(await Load("Render \"b/{msg.Value}.liquid\"")).Contains("matches no template");
        await Assert.That(await Load("Render \"b.liquid\"")).Contains("There's no template b.liquid");
        await Assert.That(await Load("Render \"{msg.Value}.liquid\"")).IsEmpty();
    }

    [Test]
    public async Task A_template_that_doesnt_parse_or_renders_a_missing_partial_is_a_load_error()
    {
        using var folder = new TemporaryFolder();
        var broken = await StartIn(folder, "Numbers to=1\n    Render \"broken.liquid\"", ("broken.liquid", "line one\n{% if %}"));
        var missing = await StartIn(folder, "Numbers to=1\n    Render \"main.liquid\"", ("main.liquid", "{% render \"nowhere\" %}"));
        var byValue = await StartIn(folder, "Numbers to=1\n    Render \"value.liquid\"", ("value.liquid", "{% include msg.Name %}"));

        await Assert.That(broken.Diagnostics).Contains("broken.liquid, at broken.liquid line 2");
        await Assert.That(missing.Diagnostics).Contains("main.liquid renders nowhere.liquid, but there's no nowhere.liquid");
        await Assert.That(byValue.Diagnostics).Contains("renders a partial named by a value");
    }

    [Test]
    public async Task Values_are_escaped_for_the_media_type_but_the_templates_own_text_isnt()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Run lua'return { text = "<b>**bold** # x</b>\27[2J\n" }'
                    Render liquid'<i>{{ msg.text }}</i>' type="text/html"
                        Sink as Html
                    Render liquid'**{{ msg.text }}**' type="text/markdown"
                        Sink as Markdown
                    Render liquid'[{{ msg.text }}]'
                        Sink as Plain
                    Render liquid'{"t": "{{ msg.text }}"}' type="application/json"
                        Sink as Json
                    Render liquid'<i>{{ msg.text | raw }}</i>' type="text/html"
                        Sink as Raw
                    Render liquid'[{{ msg.text }}]' escape=none
                        Sink as None
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run, "Html")).IsEquivalentTo(["<i>&lt;b&gt;**bold** # x&lt;/b&gt;[2J\n</i>"]);
        await Assert.That(Texts(run, "Markdown")).IsEquivalentTo(["**\\<b\\>\\*\\*bold\\*\\* \\# x\\</b\\>\\[2J\n**"]);
        await Assert.That(Texts(run, "Plain")).IsEquivalentTo(["[<b>**bold** # x</b>[2J\n]"]);
        await Assert.That(Texts(run, "Json")).IsEquivalentTo(["{\"t\": \"<b>**bold** # x</b>[2J\\n\"}"]);
        await Assert.That(Texts(run, "Raw")).IsEquivalentTo(["<i><b>**bold** # x</b>\u001b[2J\n</i>"]);
        await Assert.That(Texts(run, "None")).IsEquivalentTo(["[<b>**bold** # x</b>\u001b[2J\n]"]);
    }

    [Test]
    public async Task Meeplang_holes_escape_only_what_the_message_gave()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Run lua'return { text = "<b>" }'
                    Render meep'<i>{msg.text}</i>' type="text/html"
                        Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["<i>&lt;b&gt;</i>"]);
    }

    [Test]
    public async Task Fam_finds_each_of_a_batchs_messages_by_the_module_it_came_from()
    {
        var run = await TestRun.Start("""
            + Numbers to=1 as Left
            + Numbers to=1 as Right
            Batch 2
                Render liquid'{% if fam.Left %}L{% endif %}{% if fam.Right %}R{% endif %}{% if fam.Nowhere %}N{% endif %}{{ msg.Count }}'
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["LR2"]);
    }

    [Test]
    public async Task Rendering_stops_at_its_size_and_time_limits()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Render liquid'{% for i in (1..1000) %}xxxxxxxxxx{% endfor %}' max-size=100
                    Sink as Failed @errors
                Render liquid'{% for i in (1..100000000) %}{% for j in (1..100000000) %}x{% endfor %}{% endfor %}' timeout=100ms
                    Sink as Slow @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Error(run)).Contains("made more than 100 characters");
        await Assert.That(Error(run, "Slow")).Contains("took longer than 0.1s");
    }

    [Test]
    public async Task Render_takes_templates_and_Run_takes_scripts()
    {
        var render = await TestRun.Start("Numbers to=1\n    Render lua'return 1'", run: false);
        var run = await TestRun.Start("Numbers to=1\n    Run liquid'{{ msg }}'", run: false);
        var named = await TestRun.Start("script Page liquid\n    hello\nNumbers to=1", run: false);

        await Assert.That(render.Diagnostics).Contains("lua is a script's language; Render takes a template");
        await Assert.That(run.Diagnostics).Contains("liquid is a template language: Render takes templates");
        await Assert.That(named.Diagnostics).Contains("A template can't be named yet");
    }

    [Test]
    public async Task A_changed_template_reaches_a_running_pipeline_though_its_text_is_the_same()
    {
        using var folder = new TemporaryFolder();
        var template = Path.Combine(folder.Path, "tick.liquid");
        File.WriteAllText(template, "one");
        var pipeline = Path.Combine(folder.Path, "pipeline.meep");
        const string text = "Interval 20ms\n    Render \"tick.liquid\"\n        Sink";
        File.WriteAllText(pipeline, text);
        await using var live = TestRun.BeginLive(text, path: pipeline);
        await Wait.Until(() => Texts(live.Run).Contains("one"));

        await Assert.That(live.Pipeline.Templates.Files).IsEquivalentTo([Path.GetFullPath(template)]);
        File.WriteAllText(template, "two");
        var change = await live.Pipeline.ChangeAsync(text);

        await Assert.That(change.Applied).IsTrue();
        await Assert.That(change.Report!.ChangedAnything).IsTrue();
        await Wait.Until(() => Texts(live.Run).Contains("two"));
    }

    [Test]
    public async Task A_pipeline_its_owner_vouches_for_uses_only_templates_nobody_else_can_change()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TemporaryFolder();
        var template = Path.Combine(folder.Path, "shared.liquid");
        File.WriteAllText(template, "hi");
        File.SetUnixFileMode(template, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        var pipeline = Path.Combine(folder.Path, "pipeline.meep");
        const string text = "Numbers to=1\n    Render \"shared.liquid\"";
        File.WriteAllText(pipeline, text);

        var owned = await TestRun.Start(text, run: false, path: pipeline);
        var nobodys = await TestRun.Start(text, run: false, path: pipeline, credential: Meep2.SDK.Security.PipelineCredential.None("a test"));

        await Assert.That(owned.Diagnostics).Contains("shared.liquid can't be used, since it can be changed by others");
        await Assert.That(nobodys.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task A_pipeline_not_in_a_file_can_only_use_templates_on_its_lines()
    {
        var run = await TestRun.Start("Numbers to=1\n    Render \"a.liquid\"", run: false);

        await Assert.That(run.Diagnostics).Contains("a pipeline that isn't in a file on this machine");
    }
}

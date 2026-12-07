using Meep2.Meeplang.Editing;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

public class ScriptParsingTests
{
    [Test]
    public async Task A_named_script_takes_the_lines_under_it_without_lexing_them()
    {
        var syntax = Script.Parse("""
            script Halve lua
                -- // is floor division, 'quotes' and {braces} mean nothing here
                local half = msg.count // 2

                return { half = half }

            Interval 1s
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var script = syntax.Scripts.Single();
        await Assert.That(script.Name).IsEqualTo("Halve");
        await Assert.That(script.Language).IsEqualTo("lua");
        await Assert.That(script.Body.Text).IsEqualTo("""
            -- // is floor division, 'quotes' and {braces} mean nothing here
            local half = msg.count // 2

            return { half = half }
            """.Replace("\r", ""));
        await Assert.That(script.Body.FirstLine).IsEqualTo(2);
        await Assert.That(script.Body.At(2, 7)).IsEqualTo(new SourceSpan(3, 11, 0));
        await Assert.That(syntax.Modules.Single().Verb).IsEqualTo("Interval");
    }

    [Test]
    public async Task A_named_script_can_follow_the_modules()
    {
        var syntax = Script.Parse("""
            Interval 1s
                WriteLine "tick"

            script Last lua
                return 1
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        await Assert.That(syntax.Modules.Single().Children.Single().Verb).IsEqualTo("WriteLine");
        await Assert.That(syntax.Scripts.Single().Body.Text).IsEqualTo("return 1");
    }

    [Test]
    public async Task A_fenced_script_keeps_lines_at_the_margin_and_loses_the_fences_indent()
    {
        var syntax = Script.Parse("""
            script Banner lua
                ```lua
                return [[
            Meep
              two]] .. msg.name
                ```
            Interval 1s
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var body = syntax.Scripts.Single().Body;
        await Assert.That(body.Text).IsEqualTo("return [[\nMeep\n  two]] .. msg.name");
        await Assert.That((body.FirstCovered, body.FirstLine, body.LastCovered)).IsEqualTo((2, 3, 6));
        await Assert.That(syntax.Modules.Single().Verb).IsEqualTo("Interval");
    }

    [Test]
    public async Task A_fence_must_be_closed_and_name_the_scripts_language()
    {
        var unclosed = Script.Parse("""
            script Open lua
                ```
                return 1
            Interval 1s
            """);
        var mismatched = Script.Parse("""
            script Other lua
                ```js
                return 1
                ```
            """);

        await Assert.That(Script.Diagnostics(unclosed)).Contains("isn't closed");
        await Assert.That(unclosed.Modules.Count).IsEqualTo(0);
        await Assert.That(Script.Diagnostics(mismatched)).Contains("This fence says js, but the script is in lua.");
    }

    [Test]
    public async Task A_library_holds_scripts_named_by_it()
    {
        var syntax = Script.Parse("""
            library Conversions
                script Fahrenheit lua
                    return msg.celsius * 9 / 5 + 32
                script Kelvin lua
                    return msg.celsius + 273.15

            script Fahrenheit lua
                return 0
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        await Assert.That(string.Join(",", syntax.Scripts.Select(s => s.FullName))).IsEqualTo("Conversions.Fahrenheit,Conversions.Kelvin,Fahrenheit");
        await Assert.That(syntax.Libraries.Single().Name).IsEqualTo("Conversions");
        await Assert.That(syntax.Scripts[1].Body.Text).IsEqualTo("return msg.celsius + 273.15");
    }

    [Test]
    public async Task Only_scripts_go_in_a_library_and_each_name_once()
    {
        var syntax = Script.Parse("""
            library Tools
                Interval 1s
                script Twice lua
                    return 1
                script Twice lua
                    return 2
            """);

        await Assert.That(Script.Diagnostics(syntax)).Contains("Only scripts go in a library");
        await Assert.That(Script.Diagnostics(syntax)).Contains("Tools already has a script called Twice.");
        await Assert.That(syntax.Scripts.Single().Body.Text).IsEqualTo("return 1");
    }

    [Test]
    public async Task A_scripts_line_takes_holds_and_its_gates()
    {
        var syntax = Script.Parse("""
            script NoteTitle lua holds="meep.files.read:~/notes/**" @permission=ReadNotes @proof=signed
                return meep.read("~/notes/" .. msg.name)
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var script = syntax.Scripts.Single();
        await Assert.That(((LiteralSyntax)script.Settings.Single().Value).Value).IsEqualTo("meep.files.read:~/notes/**");
        await Assert.That(string.Join(",", script.Modifiers.Select(m => m.Name))).IsEqualTo("permission,proof");
    }

    [Test]
    public async Task A_scripts_line_refuses_what_it_doesnt_take_and_passes_over_its_lines()
    {
        var badModifier = Script.Parse("""
            script A lua @buffer=10
                local x = { 'not Meeplang' }
            """);
        var badLanguage = Script.Parse("""
            script B python
                print('not Meeplang either')
            """);
        var noLines = Script.Parse("""
            script C lua
            Interval 1s
            """);

        await Assert.That(badModifier.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(Script.Diagnostics(badModifier)).Contains("A script takes @permission and @proof, not @buffer");
        await Assert.That(badLanguage.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(Script.Diagnostics(badLanguage)).Contains("Meep doesn't run scripts in python. It runs them in lua.");
        await Assert.That(Script.Diagnostics(noLines)).Contains("This script has no lines.");
        await Assert.That(noLines.Modules.Single().Verb).IsEqualTo("Interval");
    }

    [Test]
    public async Task A_parameter_can_hold_a_script_of_its_own()
    {
        var syntax = Script.Parse("""
            Interval 1s
                Run
                    value = lua:
                        local f = msg.celsius * 9 / 5 + 32
                        return f
                    label = "x"
                    WriteLine "{msg}"
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var run = syntax.Modules.Single().Children.Single();
        var value = (ScriptSyntax)run.Arguments[0].Value;
        await Assert.That(value.Language).IsEqualTo("lua");
        await Assert.That(value.Body.Text).IsEqualTo("local f = msg.celsius * 9 / 5 + 32\nreturn f");
        await Assert.That(run.Arguments[1].Name).IsEqualTo("label");
        await Assert.That(run.Children.Single().Verb).IsEqualTo("WriteLine");
        await Assert.That(run.Extent.EndLine).IsGreaterThanOrEqualTo(5);
    }

    [Test]
    public async Task A_parameters_script_can_be_fenced()
    {
        var syntax = Script.Parse("""
            Run
                value = lua:
                    ```
                return 1
                    ```
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        // Further left than the fence, so it keeps its indentation.
        await Assert.That(((ScriptSyntax)syntax.Modules.Single().Arguments.Single().Value).Body.Text).IsEqualTo("    return 1");
    }

    [Test]
    public async Task A_parameters_script_needs_a_module_and_its_lines_below()
    {
        var inDefaults = Script.Parse("""
            defaults
                value = lua:
                    return 1
            """);
        var trailing = Script.Parse("""
            Run
                value = lua: return 1
            """);

        await Assert.That(Script.Diagnostics(inDefaults)).Contains("Settings under 'defaults' don't take scripts.");
        await Assert.That(inDefaults.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(Script.Diagnostics(trailing)).Contains("For a script of one line, write lua'…'.");
    }

    [Test]
    public async Task A_script_of_one_line_is_written_against_a_raw_string()
    {
        var syntax = Script.Parse("""
            Run lua'return msg.size / 1024' where=lua'msg.size > 1024'
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var run = syntax.Modules.Single();
        var positional = (ScriptSyntax)run.Positional!;
        await Assert.That(positional.Body.Text).IsEqualTo("return msg.size / 1024");
        await Assert.That(positional.Body.At(1, 1)).IsEqualTo(new SourceSpan(1, 9, 0));
        await Assert.That(((ScriptSyntax)run.Arguments.Single().Value).Body.Text).IsEqualTo("msg.size > 1024");
        await Assert.That(Script.Diagnostics(Script.Parse("Run py'1'"))).Contains("Meep doesn't know py. It runs scripts in lua, and renders templates in liquid, meep.");
    }

    [Test]
    public async Task A_script_file_is_included_as_a_library_named_after_it()
    {
        var files = new Dictionary<string, string>
        {
            ["/work/conversions.lua"] = "local M = {}\nfunction M.Fahrenheit(msg) return msg.celsius * 9 / 5 + 32 end\nreturn M\n",
            ["/work/unit-tools.lua"] = "return {}",
        };
        var syntax = MeeplangParser.Parse(new SourceFile("/work/main.meep", """
            #include "conversions.lua"
            #include "unit-tools.lua" sha256:0000000000000000000000000000000000000000000000000000000000000000 as Units holds="meep.files.read:~/data/**" @permission=ReadData
            Interval 1s
            """), path => files.GetValueOrDefault(path));

        await Assert.That(Script.Diagnostics(syntax)).Contains("SHA-256"); // the made-up pin doesn't match
        var conversions = syntax.Included[0].Scripts.Single();
        await Assert.That(conversions.IsModule).IsTrue();
        await Assert.That(conversions.FullName).IsEqualTo("Conversions");
        await Assert.That(conversions.Body.Text).StartsWith("local M = {}");
        var include = syntax.Includes[1];
        await Assert.That(include.Alias).IsEqualTo("Units");
        await Assert.That(((LiteralSyntax)include.Settings.Single().Value).Value).IsEqualTo("meep.files.read:~/data/**");
        await Assert.That(((LiteralSyntax)include.Modifiers.Single().Value!).Value).IsEqualTo("ReadData");
    }

    [Test]
    public async Task An_included_script_file_takes_its_settings_and_needs_a_usable_name()
    {
        var files = new Dictionary<string, string> { ["/work/tools.lua"] = "return {}", ["/work/unit-tools.lua"] = "return {}" };
        var syntax = MeeplangParser.Parse(new SourceFile("/work/main.meep", """
            #include "tools.lua" as Kit @permission=ReadData
            Interval 1s
            """), path => files.GetValueOrDefault(path));
        var unnamed = Script.Parse("#include \"unit-tools.lua\"");
        var meepWithAlias = Script.Parse("#include \"shared.meep\" as Shared");

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var script = syntax.Included.Single().Scripts.Single();
        await Assert.That(script.FullName).IsEqualTo("Kit");
        await Assert.That(script.Modifiers.Single().Name).IsEqualTo("permission");
        await Assert.That(Script.Diagnostics(unnamed)).Contains("unit-tools.lua isn't a name Meeplang can give a library.");
        await Assert.That(Script.Diagnostics(meepWithAlias)).Contains("An include of a Meeplang file takes only its file and a pin");
    }

    [Test]
    public async Task An_included_script_files_quoted_settings_keep_their_spaces()
    {
        var files = new Dictionary<string, string> { ["/work/chats.lua"] = "return {}" };
        var syntax = MeeplangParser.Parse(new SourceFile("/work/main.meep", """
            #include "chats.lua" as Chats holds="meep.files.read meep.files.write:~/x/**" @proof='a b' // a comment
            Interval 1s
            """), path => files.GetValueOrDefault(path));

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var include = syntax.Includes.Single();
        var holds = include.Settings.Single();
        await Assert.That(holds.Name).IsEqualTo("holds");
        await Assert.That(((LiteralSyntax)holds.Value).Value).IsEqualTo("meep.files.read meep.files.write:~/x/**");
        await Assert.That(holds.Value.Span).IsEqualTo(new SourceSpan(1, 37, 41));
        var proof = include.Modifiers.Single();
        await Assert.That(proof.Name).IsEqualTo("proof");
        await Assert.That(((LiteralSyntax)proof.Value!).Value).IsEqualTo("a b");
    }

    [Test]
    public async Task An_included_script_files_single_permission_needs_no_quotes()
    {
        var files = new Dictionary<string, string> { ["/work/chats.lua"] = "return {}" };
        var syntax = MeeplangParser.Parse(new SourceFile("/work/main.meep", """
            #include "chats.lua" as Chats holds=meep.files.read
            Interval 1s
            """), path => files.GetValueOrDefault(path));

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        await Assert.That(((LiteralSyntax)syntax.Includes.Single().Settings.Single().Value).Value).IsEqualTo("meep.files.read");
    }

    [Test]
    public async Task An_unclosed_quote_in_an_included_script_files_settings_is_reported_as_such()
    {
        var diagnostics = Script.Diagnostics(Script.Parse("#include \"chats.lua\" as Chats holds=\"a b"));

        await Assert.That(diagnostics).Contains("This string isn't closed with a \".");
        await Assert.That(diagnostics).DoesNotContain("Unexpected");
    }

    [Test]
    public async Task An_included_meep_file_can_hold_libraries_and_scripts()
    {
        var files = new Dictionary<string, string>
        {
            ["/work/shared.meep"] = "library Shared\n    script Double lua\n        return msg.n * 2\n",
        };
        var syntax = MeeplangParser.Parse(new SourceFile("/work/main.meep", "#include \"shared.meep\"\nInterval 1s\n"), path => files.GetValueOrDefault(path));

        await Assert.That(Script.Diagnostics(syntax)).IsEqualTo("");
        var script = syntax.Included.Single().Scripts.Single();
        await Assert.That(script.FullName).IsEqualTo("Shared.Double");
        await Assert.That(script.Body.File).IsEqualTo("/work/shared.meep");
    }

    [Test]
    public async Task Scripts_lines_arent_coloured_as_Meeplang()
    {
        var syntax = Script.Parse("""
            script Halve lua
                return msg.count // 2
            Run
                value = lua:
                    return "x"
            """);

        var tokens = Highlighter.Tokens(syntax);
        await Assert.That(tokens.Any(t => t.Line is 2 or 5)).IsFalse();
        var keyword = Highlighter.Types.ToList().IndexOf("keyword");
        await Assert.That(tokens.Any(t => t is { Line: 1, Column: 1, Length: 6 } && t.Type == keyword)).IsTrue();
        await Assert.That(tokens.Any(t => t is { Line: 4, Column: 13, Length: 3 } && t.Type == keyword)).IsTrue();
    }
}

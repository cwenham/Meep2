using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests.Scripting;

/// <summary>Verbs that take scripts: binding them, and the gates they put on a module (scripts, step 3).</summary>
public class ScriptGateTests
{
    private static PermissionName Name(string text) => PermissionName.Parse(text);

    private static readonly ModuleRegistry Registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).Add(typeof(NumberSource)).Add(typeof(Calc));

    // The gates each module carries once loaded, by its label.
    private static Dictionary<string, IReadOnlyList<PermissionName>> Gates(string text)
    {
        var (modules, diagnostics) = new PipelineLoader(Registry).Define(Script.Parse(text));
        if (diagnostics.Any(d => d.IsError))
            throw new InvalidOperationException(string.Join("\n", diagnostics));
        return modules!.Modules.ToDictionary(m => m.Info.ToString(), m => m.Permissions);
    }

    private static IReadOnlyList<string> Texts(TestRun run, string module = "Sink") => [.. run.At(module).Select(m => m.ToText())];

    [Test]
    public async Task A_verb_takes_a_script_written_on_its_line_under_a_parameter_or_by_name()
    {
        var run = await TestRun.Start("""
            library Maths
                script Square lua
                    return msg.Value * msg.Value
            script Triple lua
                return msg.Value * 3
            Numbers to=3
                Calc lua'return msg.Value * 2'
                    Sink as Doubled
                Calc
                    script = lua:
                        local n = msg.Value
                        return n + 100
                    Sink as Added
                Calc Triple
                    Sink as Tripled
                Calc Maths.Square
                    Sink as Squared
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run, "Doubled")).IsEquivalentTo(["2", "4", "6"]);
        await Assert.That(Texts(run, "Added")).IsEquivalentTo(["101", "102", "103"]);
        await Assert.That(Texts(run, "Tripled")).IsEquivalentTo(["3", "6", "9"]);
        await Assert.That(Texts(run, "Squared")).IsEquivalentTo(["1", "4", "9"]);
    }

    [Test]
    public async Task A_script_file_s_functions_are_scripts_by_its_library_s_name()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "conversions.lua"), """
            local M = {}
            function M.Double(m) return m.Value * 2 end
            return M
            """);

        var run = await TestRun.Start($"""
            #include "{folder.Path}/conversions.lua"
            Numbers to=2
                Calc Conversions.Double
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["2", "4"]);
    }

    [Test]
    public async Task A_module_that_takes_a_script_is_gated_on_its_language_and_a_named_scripts_own_gates()
    {
        var gates = Gates("""
            script Shout lua @permission=ReadNotes @proof=signed
                return 1
            Numbers to=1
                Calc lua'return 1' as Inline
                Calc Shout as Named @permission=Other
            """);

        await Assert.That(gates["Inline"]).IsEquivalentTo([Name("meep.scripts.run:lua")]);
        await Assert.That(gates["Named"]).IsEquivalentTo([Name("Other"), Name("meep.scripts.run:lua"), Name("ReadNotes")]);
    }

    [Test]
    public async Task A_pipeline_that_doesnt_hold_meep_scripts_run_for_the_language_cant_start()
    {
        const string Body = "Numbers to=1\n    Calc lua'return 1'\n        Sink\n";

        var narrowed = await TestRun.Start("#holds \"meep.scripts.run:lua\"\n" + Body);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TestRun.Start("#holds meep.files.read\n" + Body));

        await Assert.That(Texts(narrowed)).IsEquivalentTo(["1"]);
        await Assert.That(failure!.Message).Contains("Calc #2 can't start: it runs scripts, which needs meep.scripts.run:lua, and the pipeline doesn't hold it.");
    }

    [Test]
    public async Task Mistakes_in_scripts_and_their_uses_are_reported_where_they_are()
    {
        var run = await TestRun.Start("""
            script Broken lua
                local x = 1
                return = x
            Numbers to=1
                Calc Missing
                Calc 3
            """, run: false);
        var notAScriptsVerb = await TestRun.Start("Numbers to=1\n    Where lua'msg.Value > 1'\n", run: false);

        await Assert.That(run.Diagnostics).Contains("test.meep(3,5)");
        await Assert.That(run.Diagnostics).Contains("Broken, at test.meep line 3:");
        await Assert.That(run.Diagnostics).Contains("There's no script called Missing.");
        await Assert.That(run.Diagnostics).Contains("script needs a script: write it under script = lua:");
        await Assert.That(notAScriptsVerb.Diagnostics).Contains("Only a verb that runs scripts takes a lua script");
    }

    [Test]
    public async Task A_scripts_bad_gate_is_reported_on_its_line()
    {
        var syntax = Script.Parse("""
            script Shout lua @proof=sometimes
                return 1
            Numbers to=1
                Calc Shout
            """);
        var result = new PipelineLoader(Registry).Load(syntax);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(string.Join("\n", result.Diagnostics)).Contains("@proof needs the kind of proof");
    }

    [Test]
    public async Task A_scripts_error_is_an_error_message_that_follows_the_policy()
    {
        var run = await TestRun.Start("""
            Numbers to=2
                Calc lua'if msg.Value == 2 then error("two is too many") end return msg.Value'
                    Sink
                    Sink as Failed @errors
            """);

        await Assert.That(run.At("Sink").OfType<TextMessage>().Select(m => m.ToText())).IsEquivalentTo(["1"]);
        await Assert.That(run.At("Failed").OfType<Meep2.SDK.Messages.ErrorMessage>().Single().Error).Contains("two is too many");
    }
}

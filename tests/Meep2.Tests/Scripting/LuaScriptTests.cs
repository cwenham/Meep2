using Meep2.SDK.Modules;
using System.Diagnostics;
using System.Text.Json;
using Meep2.Modules;
using Meep2.Scripting;
using Meep2.SDK.Messages;

namespace Meep2.Tests.Scripting;

public sealed record Reading(decimal Celsius, string Place) : Message
{
    public Type Kind => typeof(Reading);

    public Stream Body => Stream.Null;

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public TimeSpan Age { get; init; }
}

public class LuaScriptTests
{
    private static readonly ScriptLimits Short = new(TimeSpan.FromMilliseconds(200), 16 * 1024 * 1024);

    private static object? Run(string text, Message? message = null, ScriptLimits? limits = null)
    {
        using var script = LuaScript.Compile(new ScriptSource("test", text), limits ?? ScriptLimits.Default);
        return script.Run(message);
    }

    private static ScriptException Fails(string text, Message? message = null, ScriptLimits? limits = null)
    {
        try
        {
            Run(text, message, limits);
        }
        catch (ScriptException exception)
        {
            return exception;
        }
        throw new InvalidOperationException("The script didn't fail.");
    }

    private static JsonMessage Json(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    [Test]
    public async Task A_script_reads_a_messages_properties_and_returns_a_value()
    {
        var reading = new Reading(21.5m, "kitchen");

        await Assert.That(Run("return msg.Celsius * 9 / 5 + 32", reading)).IsEqualTo(70.7m);
        await Assert.That(Run("return msg.Place:upper()", reading)).IsEqualTo("KITCHEN");
        await Assert.That(Run("local m = ... return m.Place", reading)).IsEqualTo("kitchen");
        await Assert.That(Run("return msg.Nothing", reading)).IsNull();
    }

    [Test]
    public async Task A_script_reads_JSON_by_name_and_lists_from_1()
    {
        var message = Json("""{"celsius": 20, "names": ["a", "b", "c"], "inner": {"x": 1.5}}""");

        await Assert.That(Run("return msg.celsius + 1", message)).IsEqualTo(21m);
        await Assert.That(Run("return msg.names[1] .. #msg.names", message)).IsEqualTo("a3");
        await Assert.That(Run("return msg.inner.x", message)).IsEqualTo(1.5m);
        await Assert.That(Run("local keys = {} for k in pairs(msg) do keys[#keys + 1] = k end table.sort(keys) return table.concat(keys, ',')", message))
            .IsEqualTo("Created,EmittedBy,Expires,Fam,Id,Parent,Parents,Sensitivity,Text,Value,celsius,inner,names");
        await Assert.That(Run("local n = 0 for i, v in ipairs(msg.names) do n = n + i end return n", message)).IsEqualTo(6m);
    }

    [Test]
    public async Task A_script_reads_lists_dictionaries_and_durations()
    {
        var reading = new Reading(1m, "hall") { Tags = ["x", "y"], Headers = new Dictionary<string, string> { ["Host"] = "example.com" }, Age = TimeSpan.FromSeconds(90) };

        await Assert.That(Run("return msg.Tags[2] .. #msg.Tags", reading)).IsEqualTo("y2");
        await Assert.That(Run("return msg.Headers.Host", reading)).IsEqualTo("example.com");
        await Assert.That(Run("return msg.Age", reading)).IsEqualTo(90m);
    }

    [Test]
    public async Task Tables_come_back_as_lists_and_dictionaries()
    {
        var list = (IReadOnlyList<object?>)Run("return { 1, 'two', true }")!;
        var fields = (IReadOnlyDictionary<string, object?>)Run("return { name = 'x', count = 3, items = { 1, 2 } }")!;
        var message = new Reading(1m, "hall");

        await Assert.That(list).IsEquivalentTo(new object?[] { 1m, "two", true });
        await Assert.That(fields["name"]).IsEqualTo("x");
        await Assert.That(fields["count"]).IsEqualTo(3m);
        await Assert.That((IReadOnlyList<object?>)fields["items"]!).IsEquivalentTo(new object?[] { 1m, 2m });
        await Assert.That(Run("return msg", message)).IsSameReferenceAs(message);
    }

    [Test]
    public async Task What_cant_go_in_a_message_is_refused()
    {
        await Assert.That(Fails("return print or function() end").Failure).IsEqualTo(ScriptFailure.Result);
        await Assert.That(Fails("local t = {} t[t] = 1 return t").Message).Contains("table for a key");
        await Assert.That(Fails("local t = {} t.self = t return t").Message).Contains("nested more than 64 deep");
    }

    [Test]
    public async Task The_sandbox_has_no_way_out()
    {
        foreach (var name in (string[])["io", "os", "require", "load", "loadfile", "dofile", "print", "debug", "package", "collectgarbage"])
            await Assert.That((bool)Run($"return {name} == nil")!).IsTrue();
        await Assert.That((bool)Run("return string.dump == nil")!).IsTrue();
        await Assert.That(Run("return getmetatable('')")).IsEqualTo("string");
        await Assert.That(Fails("string.upper = nil").Message).Contains("string can't be changed");
    }

    [Test]
    public async Task Nothing_a_run_leaves_reaches_the_next()
    {
        using var script = LuaScript.Compile(new ScriptSource("count", """
            count = (count or 0) + 1
            local t = setmetatable({}, { __index = function() return 1 end })
            return count + t.anything
            """), ScriptLimits.Default);

        await Assert.That(script.Run(null)).IsEqualTo(2m);
        await Assert.That(script.Run(null)).IsEqualTo(2m);
        await Assert.That(Fails("rawset(string, 'mine', 1)").Message).Contains("table expected, got userdata");
        await Assert.That(Run("return getmetatable(_G)")).IsEqualTo("globals");
    }

    [Test]
    public async Task A_message_cant_be_changed_and_hides_what_would_reach_the_process()
    {
        var reading = new Reading(1m, "hall");

        await Assert.That(Fails("msg.Celsius = 3", reading).Message).Contains("a message can't be changed");
        await Assert.That((bool)Run("return msg.Kind == nil and msg.Body == nil and msg.Leases == nil", reading)!).IsTrue();
        await Assert.That(Run("return getmetatable(msg)", reading)).IsEqualTo("message");
        await Assert.That(Run("return msg.Created", reading)).IsTypeOf<string>();
    }

    [Test]
    public async Task Text_isnt_compiled_as_bytecode()
    {
        var failure = Fails("\u001bLua");

        await Assert.That(failure.Failure).IsEqualTo(ScriptFailure.Syntax);
    }

    [Test]
    public async Task Errors_name_the_line_of_the_file()
    {
        var source = new ScriptSource("NoteTitle", "local a = 1\nreturn a + nil", "/work/notes.meep", 12);
        var runtime = Assert.Throws<ScriptException>(() => LuaScript.Compile(source, ScriptLimits.Default).Run(null));
        var syntax = Assert.Throws<ScriptException>(() => LuaScript.Compile(source with { Text = "return = 1" }, ScriptLimits.Default));

        await Assert.That(runtime.Failure).IsEqualTo(ScriptFailure.Runtime);
        await Assert.That(runtime.Message).StartsWith("NoteTitle, at notes.meep line 13: attempt to perform arithmetic on a nil value");
        await Assert.That(runtime.ScriptLine).IsEqualTo(2);
        await Assert.That(syntax.Failure).IsEqualTo(ScriptFailure.Syntax);
        await Assert.That(syntax.Message).StartsWith("NoteTitle, at notes.meep line 12:");
    }

    [Test]
    public async Task A_message_s_missing_member_raises_where_the_script_reads_it()
    {
        var failure = Fails("local x = 1\nreturn msg.Place.Missing.Deeper", new Reading(1m, "hall"));

        await Assert.That(failure.Message).StartsWith("test, at line 2:");
    }

    [Test]
    [Arguments("while true do end")]
    [Arguments("while true do pcall(function() while true do end end) end")]
    [Arguments("local t = {} for i = 1, 100 do t[i] = i end table.sort(t, function(a, b) while true do end end)")]
    [Arguments("local co = coroutine.wrap(function() while true do end end) co()")]
    [Arguments("while true do coroutine.resume(coroutine.create(function() while true do end end)) end")]
    public async Task A_script_stops_when_its_time_is_up(string text)
    {
        var watch = Stopwatch.StartNew();
        var failure = Fails(text, limits: Short);

        await Assert.That(failure.Failure).IsEqualTo(ScriptFailure.Timeout);
        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(3));
    }

    [Test]
    [Arguments("return string.rep('x', 64 * 1024 * 1024)")]
    [Arguments("local t = {} for i = 1, 1e9 do t[i] = i end")]
    [Arguments("local s = 'x' while true do s = s .. s end")]
    public async Task A_script_stops_when_its_memory_is_used_up(string text)
    {
        using var script = LuaScript.Compile(new ScriptSource("big", text), new ScriptLimits(TimeSpan.FromSeconds(10), 2 * 1024 * 1024));

        var failure = Assert.Throws<ScriptException>(() => script.Run(null));

        await Assert.That(failure.Failure).IsEqualTo(ScriptFailure.Memory);
        await Assert.That(failure.Message).Contains("memory limit of 2 MB");
    }

    [Test]
    public async Task A_state_still_works_after_a_failure()
    {
        using var script = LuaScript.Compile(new ScriptSource("flaky", "if msg.Place == 'loop' then while true do end end if msg.Place == 'big' then return string.rep('x', 1e8) end return msg.Place"), Short with { Memory = 2 * 1024 * 1024 });

        await Assert.That(Assert.Throws<ScriptException>(() => script.Run(new Reading(0, "loop"))).Failure).IsEqualTo(ScriptFailure.Timeout);
        await Assert.That(Assert.Throws<ScriptException>(() => script.Run(new Reading(0, "big"))).Failure).IsEqualTo(ScriptFailure.Memory);
        await Assert.That(script.Run(new Reading(0, "fine"))).IsEqualTo("fine");
    }

    [Test]
    public async Task A_modules_functions_are_found_and_run_by_name()
    {
        var source = new ScriptSource("Conversions", """
            local M = {}
            function M.Fahrenheit(m) return m.Celsius * 9 / 5 + 32 end
            function M.Kelvin(m) return m.Celsius + 273.15 end
            M.notAFunction = 3
            return M
            """, "/work/conversions.lua");

        using var kelvin = LuaScript.Compile(source, ScriptLimits.Default, "Kelvin");

        await Assert.That(LuaScript.FunctionsOf(source, ScriptLimits.Default)).IsEquivalentTo(new[] { "Fahrenheit", "Kelvin" });
        await Assert.That(kelvin.Run(new Reading(10m, "hall"))).IsEqualTo(283.15m);
        await Assert.That(Assert.Throws<ScriptException>(() => LuaScript.Compile(source, ScriptLimits.Default, "Rankine").Run(new Reading(1m, "x"))).Message)
            .Contains("this file has no function called Rankine");
        await Assert.That(Assert.Throws<ScriptException>(() => LuaScript.FunctionsOf(source with { Text = "return 3" }, ScriptLimits.Default)).Message)
            .Contains("returns number, not a table of its functions");
    }

    [Test]
    public async Task Runs_on_many_threads_at_once_each_get_their_own_answer()
    {
        using var script = LuaScript.Compile(new ScriptSource("double", "local n = msg.Celsius for i = 1, 1000 do end return n * 2"), ScriptLimits.Default);

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => script.Run(new Reading(i, "x")))));

        await Assert.That(results).IsEquivalentTo(Enumerable.Range(0, 200).Select(i => (object?)(i * 2m)));
    }

    [Test]
    public async Task Limits_are_checked_against_a_ceiling()
    {
        await Assert.That(ScriptLimits.Default.WhyNot(ScriptLimits.Ceiling)).IsNull();
        await Assert.That(new ScriptLimits(TimeSpan.FromMinutes(1), ScriptLimits.Default.Memory).WhyNot(ScriptLimits.Ceiling)).Contains("at most 10 s");
        await Assert.That(new ScriptLimits(TimeSpan.FromSeconds(1), 1024L * 1024 * 1024).WhyNot(ScriptLimits.Ceiling)).Contains("at most 256 MB");
        await Assert.That(new ScriptLimits(TimeSpan.FromSeconds(1), 1024).WhyNot(ScriptLimits.Ceiling)).Contains("at least 1 MB");
    }
}

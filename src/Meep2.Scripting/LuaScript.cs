using System.Collections.Concurrent;
using Meep2.Scripting.Lua;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Scripting;

/// <summary>
/// A Lua script, compiled, ready to run for each message in a sandbox, within its limits. It keeps a Lua state for
/// each message it's running for at once, made as they're needed and kept for the next, so a script compiles once
/// for each thread that runs it, and nothing a run leaves behind reaches the next (Q344).
/// </summary>
/// <example>
/// <code>
/// using var script = LuaScript.Compile(new ScriptSource("Fahrenheit", "return msg.celsius * 9 / 5 + 32"), ScriptLimits.Default);
/// var fahrenheit = script.Run(message);
/// </code>
/// </example>
public sealed class LuaScript : EmbeddedScript, IDisposable
{
    private readonly ConcurrentBag<LuaState> _idle = [];
    private bool _disposed;

    private LuaScript(ScriptSource source, ScriptLimits limits, string? function, Attenuation? holds)
    {
        Source = source;
        Limits = limits;
        Function = function;
        Holds = holds ?? new Attenuation(Name, []);
    }

    /// <inheritdoc/>
    public override string Name => Function is null ? Source.Name : $"{Source.Name}.{Function}";

    /// <inheritdoc/>
    public override string Language => "lua";

    /// <summary>The script's text and where it's written.</summary>
    public ScriptSource Source { get; }

    /// <summary>How long it may run and how much memory it may use.</summary>
    public ScriptLimits Limits { get; }

    /// <summary>For a module's file, the function in it that this runs; null when the text is the script.</summary>
    public string? Function { get; }

    /// <summary>
    /// Which of Meep's permissions it may use, from its <c>holds=</c> (Q335): what <c>meep.read</c> and the like check
    /// besides the message's own. None unless it says.
    /// </summary>
    public Attenuation Holds { get; }

    /// <summary>
    /// Compiles a script, whose text is run for each message, with <c>msg</c> the message. With
    /// <paramref name="function"/>, the text is a module's file, which returns a table of functions (Q346), and the
    /// function of that name is called with the message.
    /// </summary>
    /// <exception cref="ScriptException">The text isn't valid Lua.</exception>
    public static LuaScript Compile(ScriptSource source, ScriptLimits limits, string? function = null, Attenuation? holds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        var script = new LuaScript(source, limits, function, holds);
        script._idle.Add(new LuaState(source, limits, function));
        return script;
    }

    /// <summary>The names of the functions a module's file returns, by running it once, with no message.</summary>
    /// <exception cref="ScriptException">The file isn't valid Lua, failed, or didn't return a table.</exception>
    public static IReadOnlyList<string> FunctionsOf(ScriptSource source, ScriptLimits limits)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        using var state = new LuaState(source, limits, function: null);
        return state.Functions();
    }

    /// <summary>
    /// Runs the script for a message and gives back what it returned: null, a bool, a decimal (or a double too big
    /// for one), text, a list, a dictionary with text keys, or a value from the message itself.
    /// </summary>
    /// <exception cref="ScriptException">It raised an error, ran out of time or memory, or returned something that can't go in a message.</exception>
    public override object? Run(Message? message, ModuleContext? context = null) => Run(message, context, state: null);

    /// <summary>
    /// Runs the script for a message, with <paramref name="state"/> as the global <c>state</c>, read as the message is,
    /// as a state machine's script reads where its machine is.
    /// </summary>
    /// <exception cref="ScriptException">It raised an error, ran out of time or memory, or returned something that can't go in a message.</exception>
    public override object? Run(Message? message, ModuleContext? context, object? state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Meep can't see what a script does with what it reads, so one that can send a message on is given only messages
        // that may leave (sensitivity.md, Q849).
        if (message is not null)
            context?.DemandClear(message, Exit.Allowed(Holds));
        var lua = _idle.TryTake(out var idle) ? idle : new LuaState(Source, Limits, Function);
        try
        {
            var result = lua.Run(message, context, Holds, state);
            Return(lua);
            return result;
        }
        catch (Exception exception) when (exception is ScriptException or PermissionDeniedException or NotClearedException)
        {
            Return(lua); // the state is sound; only the run failed
            throw;
        }
        catch
        {
            lua.Dispose();
            throw;
        }
    }

    /// <summary>Closes the script's Lua states.</summary>
    public void Dispose()
    {
        _disposed = true;
        while (_idle.TryTake(out var state))
            state.Dispose();
    }

    private void Return(LuaState state)
    {
        if (_disposed)
            state.Dispose();
        else
            _idle.Add(state);
    }
}

using System.Security.Cryptography;
using System.Text;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// The state machines' models a pipeline has, from its <c>machine</c> blocks and those of the files it includes,
/// compiled once when it loads (change-check.md): conditions and action fields as Meeplang expressions, scripts through
/// <see cref="ScriptCatalog"/>.
/// </summary>
internal sealed class MachineCatalog
{
    private readonly Dictionary<string, Compiled> _models = new(StringComparer.Ordinal);
    private readonly Diagnostics _diagnostics;
    private readonly CompileScope _scope;
    private readonly ScriptCatalog _scripts;

    public MachineCatalog(PipelineSyntax syntax, Diagnostics diagnostics, CompileScope scope, ScriptCatalog scripts)
    {
        _diagnostics = diagnostics;
        _scope = scope;
        _scripts = scripts;
        foreach (var file in (IEnumerable<PipelineSyntax>)[syntax, .. syntax.Included])
        {
            foreach (var block in file.Machines)
            {
                if (_models.ContainsKey(block.Name))
                {
                    diagnostics.Error($"There's already a machine called {block.Name}.", block.NameSpan);
                    continue;
                }
                if (Compile(block) is { } compiled)
                    _models[block.Name] = compiled;
            }
        }
    }

    /// <summary>The models, by name.</summary>
    public IEnumerable<MachineModel> Models => _models.Values.Select(m => m.Model);

    /// <summary>
    /// The model a parameter's value means: a model's name, bare or in quotes, or an expression worked out for each
    /// message. The scripts of every model it could choose are added to <paramref name="uses"/>, so the module is gated
    /// on running them.
    /// </summary>
    /// <exception cref="BindException">It names a model the pipeline doesn't have.</exception>
    public MachineChoice Choose(ExpressionSyntax value, CompileScope scope, string text, List<ScriptUse> uses)
    {
        string? named = value switch
        {
            NameSyntax { Name: not ("msg" or "fam") } name when !scope.Constants.ContainsKey(name.Name) => name.Name,
            LiteralSyntax { Value: string literal } => literal,
            _ when !ExpressionCompiler.UsesMessage(value) => ExpressionCompiler.Evaluate(value, scope).Value?.ToString(),
            _ => null,
        };
        if (named is not null)
        {
            if (!_models.TryGetValue(named, out var model))
            {
                throw new BindException(
                    $"There's no machine called {named}." + (_models.Count == 0 ? " Write one with machine Name, and its states under it." : Suggestions.For(named, _models.Keys)),
                    value.Span);
            }
            uses.AddRange(model.Scripts);
            return MachineChoice.Of(model.Model);
        }
        foreach (var model in _models.Values)
            uses.AddRange(model.Scripts);
        var computed = new CompiledComputed<string>(value, scope, text);
        return MachineChoice.ByName(computed, [.. Models]);
    }

    private sealed record Compiled(MachineModel Model, IReadOnlyList<ScriptUse> Scripts);

    private Compiled? Compile(MachineBlock block)
    {
        var errors = _diagnostics.Items.Count(d => d.IsError);
        Check(block.Root, block, isRoot: true);
        if (_diagnostics.Items.Count(d => d.IsError) > errors)
            return null;

        var states = new Dictionary<MachineStateSyntax, MachineState>();
        var root = Build(block.Root, states);
        var unhandled = block.Root.Unhandled?.Value == "error" ? Unhandled.Error : Unhandled.Ignore;
        MachineModel model;
        try
        {
            model = new MachineModel(block.Name, Hash(block), root, unhandled);
        }
        catch (ArgumentException exception)
        {
            _diagnostics.Error(exception.Message, block.NameSpan);
            return null;
        }

        var uses = new List<ScriptUse>();
        foreach (var (syntax, state) in states)
        {
            foreach (var move in syntax.Moves)
            {
                if (model.Resolve(move.Target, out var why) is not { } target)
                {
                    _diagnostics.Error(why!, move.TargetSpan);
                    continue;
                }
                state.Add(new MachineOn(move.Text, Condition(move), target));
            }
            foreach (var action in syntax.Entry)
                state.AddEntry(Action(action));
            foreach (var action in syntax.Exit)
                state.AddExit(Action(action));
            if (syntax.Script is { } script)
            {
                try
                {
                    var label = $"{block.Name}'s {(syntax == block.Root ? "machine" : state.Chain)}";
                    var use = _scripts.Resolve(script, "script", label, settings: null);
                    state.Script = use.Script;
                    uses.Add(use);
                }
                catch (BindException exception)
                {
                    _diagnostics.Error(exception.Message, exception.Span);
                }
            }
        }
        return _diagnostics.Items.Count(d => d.IsError) > errors ? null : new Compiled(model, uses);
    }

    // What the parser can't check alone: start names a state under it, remember and start only where there are states.
    private void Check(MachineStateSyntax state, MachineBlock block, bool isRoot)
    {
        if (state.Start is { } start && state.Children.All(c => c.Name != start.Name))
            _diagnostics.Error($"{(isRoot ? block.Name : state.Name)} starts in {start.Name}, but has no state called {start.Name} under it.", start.Span);
        if (!isRoot && state.Remember && state.Children.Count == 0)
            _diagnostics.Warning($"{state.Name} has no states under it, so it has nothing to remember.", state.Span);
        foreach (var child in state.Children)
            Check(child, block, isRoot: false);
    }

    private static MachineState Build(MachineStateSyntax syntax, Dictionary<MachineStateSyntax, MachineState> states)
    {
        var state = new MachineState(syntax.Name)
        {
            StartName = syntax.Start?.Name,
            Remember = syntax.Remember,
            AllowsAny = syntax.AllowsAny,
        };
        foreach (var (name, _) in syntax.Allowed)
            state.Allow(name);
        states[syntax] = state;
        foreach (var child in syntax.Children)
            state.Add(Build(child, states));
        return state;
    }

    // A move's condition: a string alone matches a message whose text it is; anything else is a Meeplang condition,
    // compiled for each type of message it meets.
    private Func<Message, bool> Condition(MachineOnSyntax move)
    {
        if (move.Condition is LiteralSyntax { Value: string text })
            return message => string.Equals(TextOf(message), text, StringComparison.Ordinal);
        var computed = new CompiledComputed<bool>(move.Condition, _scope, move.Text);
        return computed.Evaluate;
    }

    // The text a message is, for a move written as a string alone: its content as text, trimmed, or a JSON string's value.
    private static string? TextOf(Message message) => message switch
    {
        IHasText text => text.Text.Trim(),
        IHasDynamicMembers dynamic when dynamic.TryGetMember("text", out var value) && value is string member => member.Trim(),
        _ => null,
    };

    private MachineAction Action(MachineActionSyntax action)
    {
        var fields = new List<KeyValuePair<string, Computed<object?>>>();
        foreach (var field in action.Fields)
        {
            Computed<object?> value;
            if (ExpressionCompiler.UsesMessage(field.Value))
            {
                value = new CompiledComputed<object?>(field.Value, _scope, field.Name);
            }
            else
            {
                try
                {
                    value = Computed<object?>.Constant(ExpressionCompiler.Evaluate(field.Value, _scope).Value);
                }
                catch (BindException exception)
                {
                    _diagnostics.Error(exception.Message, exception.Span);
                    continue;
                }
            }
            fields.Add(KeyValuePair.Create(field.Name, value));
        }
        return new MachineAction(action.Name, fields);
    }

    // The model's hash: its name and its lines, without blank lines, trailing spaces or comment lines, so only a change
    // to what it says gives another.
    private static string Hash(MachineBlock block)
    {
        var text = new StringBuilder(block.Name).Append('\n');
        foreach (var line in block.Body.Text.Split('\n'))
        {
            var trimmed = line.TrimEnd();
            if (trimmed.Length == 0 || trimmed.TrimStart().StartsWith("//", StringComparison.Ordinal))
                continue;
            text.Append(trimmed).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }
}

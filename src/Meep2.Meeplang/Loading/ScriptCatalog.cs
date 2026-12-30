using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Scripting;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// A script a module's parameter takes, compiled, and the gates it puts on the module: <c>meep.scripts.run</c> for its
/// language, and any <c>@permission</c> and <c>@proof</c> a named script carries (scripts.md, gate 2).
/// </summary>
/// <param name="Script">The script, ready to run.</param>
/// <param name="Permissions">The permissions a message needs to reach a module that runs it.</param>
/// <param name="Proofs">The kinds of proof those permissions' credentials must have, or none for any.</param>
/// <param name="Holds">What its <c>holds=</c> lets it use.</param>
internal sealed record ScriptUse(EmbeddedScript Script, IReadOnlyList<PermissionName> Permissions, IReadOnlyList<Proof> Proofs, Attenuation Holds)
{
    /// <summary>Where it could send what it's given (<see cref="Exit.Allowed"/>).</summary>
    public Exit Exit { get; } = Exit.Allowed(Holds);

    /// <summary>
    /// Whether its <c>holds=</c> lets it fetch (<c>meep.network.send</c>), so what it returns may be made from text from
    /// outside, and is trusted with nothing unless the module's <c>@trust</c> says (Q373).
    /// </summary>
    public bool Fetches => Exit.Kind != ExitKind.None;

    /// <summary>
    /// Whether its <c>holds=</c> lets it read files (<c>meep.files.read</c>), so what it returns may be made from one that
    /// nobody has said is benign.
    /// </summary>
    public bool ReadsFiles => Holds.Holds.Any(held => held.Name == MeepPermissions.FilesRead);
}

/// <summary>
/// What a module says about the scripts it takes, on its own line: <c>holds=</c> for a script written there (Q352),
/// and <c>timeout=</c> and <c>memory=</c> for any it runs.
/// </summary>
/// <param name="Holds">What a script written on the module's line may use, or null if it doesn't say.</param>
/// <param name="Limits">How long its scripts may run and how much memory they may use.</param>
internal sealed record ScriptSettings(IReadOnlyList<PermissionName>? Holds, ScriptLimits Limits);

/// <summary>
/// The scripts a pipeline can use, by name: those named in its own file and in the files it includes, and the
/// functions of the script files it includes (Q346). Each is compiled once, when the pipeline loads, so mistakes in
/// them are reported then, used or not; scripts written under a parameter are compiled as they're bound.
/// </summary>
internal sealed class ScriptCatalog
{
    /// <summary>The settings a module's line can give the scripts it takes, unless its verb has parameters of those names.</summary>
    public static readonly string[] SettingNames = ["holds", "timeout", "memory"];

    private readonly Dictionary<string, Entry> _named = new(StringComparer.Ordinal);
    private readonly List<LuaScript> _compiled = [];
    private readonly Diagnostics _diagnostics;
    private readonly PipelineSyntax _syntax;
    private readonly ScriptLimits _limits;
    private readonly ScriptLimits _ceiling;

    public ScriptCatalog(PipelineSyntax syntax, Diagnostics diagnostics, ScriptLimits limits, ScriptLimits ceiling, TemplateCatalog? templates = null)
    {
        Templates = templates ?? new TemplateCatalog(syntax, new Dictionary<string, ConstantValue>(), ownersAlone: false);
        _syntax = syntax;
        _diagnostics = diagnostics;
        _limits = limits;
        _ceiling = ceiling;
        foreach (var file in (IEnumerable<PipelineSyntax>)[syntax, .. syntax.Included])
        {
            foreach (var block in file.Scripts)
                Add(file, block);
        }
    }

    /// <summary>The templates the pipeline renders, which are written as scripts are but in a template language.</summary>
    public TemplateCatalog Templates { get; }

    /// <summary>The state machines' models the pipeline has, whose scripts are among these; set once they're compiled.</summary>
    public MachineCatalog? Machines { get; set; }

    /// <summary>
    /// The template a parameter's value means, with the module's <c>timeout=</c>, or the pipeline's limit if it
    /// doesn't say, and its <c>@expose</c>.
    /// </summary>
    /// <exception cref="BindException">The value isn't a template, or names one that can't be used.</exception>
    public Template ResolveTemplate(ExpressionSyntax value, Func<ExpressionSyntax, Computed<string>> name, string label, ScriptSettings? settings, Exposures exposed) =>
        Templates.Resolve(value, name, label, settings?.Limits ?? _limits, exposed);

    /// <summary>Every name a script can be used by, for suggestions and tools.</summary>
    public IEnumerable<string> Names => _named.Keys;

    /// <summary>Every script compiled for this load, for the pipeline to dispose of when it finishes (Q351).</summary>
    public IReadOnlyList<LuaScript> Compiled => _compiled;

    /// <summary>
    /// What a module's <c>holds=</c>, <c>timeout=</c> and <c>memory=</c> say, with the pipeline's limits for what they
    /// don't; or null, having said why, if one is a mistake or more than this machine allows.
    /// </summary>
    public ScriptSettings? Settings(IReadOnlyList<ArgumentSyntax> settings, string holder)
    {
        var limits = _limits;
        IReadOnlyList<PermissionName>? holds = null;
        var ok = true;
        foreach (var setting in settings)
        {
            switch (setting.Name)
            {
                case "holds":
                    holds = HoldsOf([setting], holder).Holds;
                    break;
                case "timeout":
                    if (OptionsBuilder.ScriptTimeout(setting.Value, _diagnostics) is { } timeout)
                        limits = limits with { Timeout = timeout };
                    else
                        ok = false;
                    break;
                case "memory":
                    if (OptionsBuilder.ScriptMemory(setting.Value, _diagnostics) is { } memory)
                        limits = limits with { Memory = memory };
                    else
                        ok = false;
                    break;
            }
        }
        if (limits.WhyNot(_ceiling) is { } tooMuch)
        {
            _diagnostics.Error(tooMuch, settings.First(s => s.Name is "timeout" or "memory").Value.Span);
            ok = false;
        }
        return ok ? new ScriptSettings(holds, limits) : null;
    }

    /// <summary>
    /// The script a parameter's value means: one written under the parameter or on one line, or a named script, by its
    /// name or its library's and its own.
    /// </summary>
    /// <exception cref="BindException">The value isn't a script, names none, or the script doesn't compile.</exception>
    public ScriptUse Resolve(ExpressionSyntax value, string parameter, string label, ScriptSettings? settings)
    {
        var limits = settings?.Limits ?? _limits;
        if (value is ScriptSyntax inline)
        {
            if (ScriptLanguages.IsTemplate(inline.Language))
                throw new BindException($"{inline.Language} is a template language: Render takes templates, and {parameter} takes a script, in {string.Join(", ", ScriptLanguages.All)}.", inline.Span);
            var called = $"{label}'s {parameter}";
            var source = new ScriptSource(called, inline.Body.Text, FileOf(inline.Body), inline.Body.FirstLine);
            var holds = new Attenuation(called, settings?.Holds ?? []);
            return new ScriptUse(Compile(source, null, inline.Body, holds, limits), [RunPermission(inline.Language)], [], holds);
        }
        var name = value switch
        {
            NameSyntax named => named.Name,
            MemberSyntax { Target: NameSyntax library } member => $"{library.Name}.{member.Member}",
            _ => null,
        };
        if (name is null)
        {
            throw new BindException(
                $"{parameter} needs a script: write it under {parameter} = lua:, on one line as lua'…', or name one, as in {parameter} = Fahrenheit.",
                value.Span);
        }
        if (!_named.TryGetValue(name, out var entry))
            throw new BindException($"There's no script called {name}." + Suggestions.For(name, _named.Keys), value.Span);
        if (entry.Script is null)
            throw new BindException($"{name} has mistakes in it, so it can't be used.", value.Span);
        if (settings?.Holds is not null)
            throw new BindException($"{name} has its own holds=, on its own line; a module's holds= is for a script written on the module's line.", value.Span);
        var script = limits == _limits ? entry.Script : Compile(entry.Source, entry.Function, entry.Body, entry.Holds, limits);
        return new ScriptUse(script, entry.Permissions, entry.Proofs, entry.Holds);
    }

    // A named script, or a script file's functions, under the names they're used by.
    private void Add(PipelineSyntax file, ScriptBlock block)
    {
        var (permissions, proofs) = Gates(block);
        var holds = HoldsOf(block.Settings, block.FullName);
        var source = new ScriptSource(block.FullName, block.Body.Text, FileOf(block.Body) ?? file.Source.Path, block.Body.FirstLine);
        if (!block.IsModule)
        {
            if (Taken(block.FullName, block.NameSpan))
                return;
            _named[block.FullName] = new Entry(TryCompile(source, null, block.Body, holds), permissions, proofs, source, null, block.Body, holds);
            return;
        }

        IReadOnlyList<string> functions;
        try
        {
            functions = LuaScript.FunctionsOf(source, _limits);
        }
        catch (ScriptException exception)
        {
            _diagnostics.Error(exception.Message, exception.ScriptLine is { } line ? block.Body.At(line) : block.NameSpan);
            return;
        }
        if (functions.Count == 0)
            _diagnostics.Error($"{Path.GetFileName(block.Path)} returns no functions, so {block.FullName} has no scripts to use.", block.NameSpan);
        foreach (var function in functions)
        {
            var full = $"{block.FullName}.{function}";
            if (!Taken(full, block.NameSpan))
                _named[full] = new Entry(TryCompile(source, function, block.Body, holds with { Holder = full }), permissions, proofs, source, function, block.Body, holds with { Holder = full });
        }
    }

    private bool Taken(string name, SourceSpan span)
    {
        if (!_named.ContainsKey(name))
            return false;
        _diagnostics.Error($"There's already a script called {name}.", span);
        return true;
    }

    private EmbeddedScript? TryCompile(ScriptSource source, string? function, ScriptBody body, Attenuation holds)
    {
        try
        {
            return Compile(source, function, body, holds);
        }
        catch (BindException exception)
        {
            _diagnostics.Error(exception.Message, exception.Span);
            return null;
        }
    }

    private EmbeddedScript Compile(ScriptSource source, string? function, ScriptBody body, Attenuation? holds = null, ScriptLimits? limits = null)
    {
        try
        {
            var script = LuaScript.Compile(source, limits ?? _limits, function, holds);
            _compiled.Add(script);
            return script;
        }
        catch (ScriptException exception)
        {
            throw new BindException(exception.Message, exception.ScriptLine is { } line ? body.At(line) : body.At(1));
        }
    }

    // A named script's own gates, from its line or its #include line: meep.scripts.run for its language, then its
    // @permission and @proof, which apply wherever it's used.
    private (IReadOnlyList<PermissionName> Permissions, IReadOnlyList<Proof> Proofs) Gates(ScriptBlock block)
    {
        List<PermissionName> permissions = [RunPermission(block.Language)];
        List<Proof> proofs = [];
        foreach (var modifier in block.Modifiers)
        {
            var text = modifier.Value switch
            {
                null => null,
                LiteralSyntax { Value: string literal } => literal,
                var value => ExpressionText.Of(value),
            };
            if (modifier.Name == "permission")
            {
                if (PermissionName.TryParse(text, out var permission))
                    permissions.Add(permission);
                else
                    _diagnostics.Error($"{text ?? "Nothing"} isn't a permission's name. @permission on a script needs one, as in @permission=ReadNotes, with a scope in quotes.", modifier.Span);
            }
            else if (OptionsBuilder.ProofsOf(text) is { } kinds)
            {
                proofs.AddRange(kinds);
            }
            else
            {
                _diagnostics.Error(OptionsBuilder.ProofNeeds, modifier.Span);
            }
        }
        return ([.. permissions.Distinct()], [.. proofs.Distinct()]);
    }

    // Which of Meep's permissions a named script may use, from its holds="…": names separated by spaces, each with a
    // scope if it has one, as #holds lists them (Q335). None unless it says.
    private Attenuation HoldsOf(IEnumerable<ArgumentSyntax> settings, string holder)
    {
        List<PermissionName> holds = [];
        foreach (var setting in settings.Where(s => s.Name == "holds"))
        {
            if (setting.Value is not LiteralSyntax { Value: string text })
            {
                _diagnostics.Error("holds= takes Meep's permissions in quotes, as in holds=\"meep.files.read:~/notes/**\".", setting.NameSpan);
                continue;
            }
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!PermissionName.TryParse(word, out var permission))
                    _diagnostics.Error($"{word} isn't a permission's name.", setting.Value.Span);
                else if (MeepPermissions.WhyNotKnown(permission) is { } unknown)
                    _diagnostics.Error(unknown, setting.Value.Span);
                else if (!MeepPermissions.IsMeeps(permission.Name))
                    _diagnostics.Error($"{permission.Name} isn't one of Meep's own permissions, and holds= lists only those, as #holds does. Gate the script with @permission={permission.Name} instead.", setting.Value.Span);
                else
                    holds.Add(permission);
            }
        }
        return new Attenuation(holder, holds);
    }

    private static PermissionName RunPermission(string language) => PermissionName.Parse($"{MeepPermissions.ScriptsRun}:{language}");

    // The file a script's lines are in: an included file's own path, or the pipeline's for its own lines.
    private string? FileOf(ScriptBody body) => body.File ?? _syntax.Source.Path;

    // A named script, compiled with the pipeline's limits, and what it takes to compile it again with a module's.
    private sealed record Entry(
        EmbeddedScript? Script,
        IReadOnlyList<PermissionName> Permissions,
        IReadOnlyList<Proof> Proofs,
        ScriptSource Source,
        string? Function,
        ScriptBody Body,
        Attenuation Holds);
}

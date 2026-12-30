namespace Meep2.Meeplang.Syntax;

/// <summary>A parsed Meeplang file.</summary>
public sealed class PipelineSyntax
{
    private readonly List<Diagnostic> _diagnostics;
    private readonly List<PipelineSyntax> _included = [];

    internal PipelineSyntax(
        SourceFile source,
        IReadOnlyList<ArgumentSyntax> defaults,
        IReadOnlyList<ConstantSyntax> constants,
        IReadOnlyList<PluginDirective> plugins,
        IReadOnlyList<ModuleSyntax> modules,
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<TemplateBlock>? templates = null,
        IReadOnlyList<IncludeDirective>? includes = null)
    {
        Source = source;
        Defaults = defaults;
        Constants = constants;
        Plugins = plugins;
        Modules = modules;
        _diagnostics = [.. diagnostics];
        Templates = templates ?? [];
        Includes = includes ?? [];
    }

    /// <summary>The file this came from.</summary>
    public SourceFile Source { get; }

    /// <summary>Settings from the <c>defaults</c> block.</summary>
    public IReadOnlyList<ArgumentSyntax> Defaults { get; }

    /// <summary>The <c>const</c> declarations, in order.</summary>
    public IReadOnlyList<ConstantSyntax> Constants { get; }

    /// <summary>The <c>choices</c> declarations, in order.</summary>
    public IReadOnlyList<ChoicesSyntax> Choices { get; init; } = [];

    /// <summary>The <c>#plugin</c> lines, in order.</summary>
    public IReadOnlyList<PluginDirective> Plugins { get; }

    /// <summary>The modules written at the left margin, in order, including <c>+</c> lines.</summary>
    public IReadOnlyList<ModuleSyntax> Modules { get; }

    /// <summary>The <c>template</c> blocks, in order.</summary>
    public IReadOnlyList<TemplateBlock> Templates { get; }

    /// <summary>The <c>#include</c> lines, in order.</summary>
    public IReadOnlyList<IncludeDirective> Includes { get; }

    /// <summary>The <c>#permission</c> lines, in order, which narrow the trust store's definitions for this pipeline.</summary>
    public IReadOnlyList<PermissionDirective> Permissions { get; init; } = [];

    /// <summary>
    /// The <c>#holds</c> lines, in order, which say which of Meep's own permissions the pipeline starts with, or null if
    /// it has none, and so starts with everything its credential holds.
    /// </summary>
    public IReadOnlyList<HoldsDirective>? Holds { get; init; }

    /// <summary>
    /// The named scripts, in order: those at the left margin, those in <c>library</c> blocks, or for a script file an
    /// <c>#include</c> brought in, the file itself.
    /// </summary>
    public IReadOnlyList<ScriptBlock> Scripts { get; init; } = [];

    /// <summary>The <c>library</c> blocks, in order.</summary>
    public IReadOnlyList<LibraryBlock> Libraries { get; init; } = [];

    /// <summary>The <c>machine</c> blocks, in order: state machines' models, for <c>Change</c> and <c>Check</c>.</summary>
    public IReadOnlyList<MachineBlock> Machines { get; init; } = [];

    /// <summary>The files <c>#include</c> brought in, and those they brought in, parsed, in the order they were met.</summary>
    public IReadOnlyList<PipelineSyntax> Included => _included;

    /// <summary>Problems found while parsing, the included files' among them.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    /// <summary>Whether parsing found any errors.</summary>
    public bool HasErrors => _diagnostics.Any(d => d.IsError);

    internal void AddIncluded(PipelineSyntax included)
    {
        _included.Add(included);
        _diagnostics.AddRange(included._diagnostics);
    }

    internal void AddDiagnostic(Diagnostic diagnostic) => _diagnostics.Add(diagnostic);

    /// <summary>
    /// This file with other modules in place of its own: the modules once templates are copied in, which is what's
    /// built and matched.
    /// </summary>
    internal PipelineSyntax WithModules(IReadOnlyList<ModuleSyntax> modules)
    {
        var copy = new PipelineSyntax(Source, Defaults, Constants, Plugins, modules, [], Templates, Includes) { Choices = Choices, Permissions = Permissions, Holds = Holds, Scripts = Scripts, Libraries = Libraries, Machines = Machines };
        copy._diagnostics.AddRange(_diagnostics);
        copy._included.AddRange(_included);
        return copy;
    }

    /// <summary>
    /// The lines of this file that are scripts' own text: named scripts' bodies, and those written under a parameter,
    /// fences included, but not a one-line <c>lua'…'</c>, which shares its line with Meeplang. Machine blocks' lines
    /// too: they have a grammar of their own, though <c>Highlighter</c> knows it.
    /// </summary>
    public IReadOnlySet<int> ScriptLines()
    {
        var bodies = Scripts.Where(s => !s.IsModule).Select(s => s.Body)
            .Concat(Machines.Select(m => m.Body))
            .Concat(InlineScripts().Where(s => s.Body.FirstCovered != s.Span.Line).Select(s => s.Body))
            .Where(b => b.File is null);
        return bodies.SelectMany(b => Enumerable.Range(b.FirstCovered, b.LastCovered - b.FirstCovered + 1)).ToHashSet();
    }

    /// <summary>
    /// Whether a place in this file, counting lines and columns from 1, is in a script's own text: on a script's
    /// lines, or between the quotes of a one-line <c>lua'…'</c>. Tools that know Meeplang leave such places alone.
    /// </summary>
    public bool IsInScript(int line, int column) =>
        ScriptLines().Contains(line)
        || InlineScripts().Any(s => s.Body.FirstCovered == s.Span.Line && s.Span.File is null && s.Span.Line == line
            && column > s.Span.Column + s.Language.Length && column < s.Span.Column + s.Span.Length);

    // The scripts written as parameters' values in this file's modules and templates.
    private IEnumerable<ScriptSyntax> InlineScripts() =>
        Modules.Concat(Templates.SelectMany(t => t.Body)).SelectMany(InlineScriptsOf);

    private static IEnumerable<ScriptSyntax> InlineScriptsOf(ModuleSyntax module) =>
        module.Arguments.Select(a => a.Value).Append(module.Positional).OfType<ScriptSyntax>()
            .Concat(module.Children.SelectMany(InlineScriptsOf));

    /// <summary>The source text a span covers, in this file or, for a span that says so, in one it includes.</summary>
    public string TextOf(SourceSpan span)
    {
        var source = span.File is { } file && file != Source.Path ? Included.FirstOrDefault(i => i.Source.Path == file)?.Source : Source;
        if (source is null)
            return "";
        var lines = source.Text.Split('\n');
        if (span.Line < 1 || span.Line > lines.Length)
            return "";
        var line = lines[span.Line - 1].TrimEnd('\r');
        var start = Math.Clamp(span.Column - 1, 0, line.Length);
        var length = Math.Clamp(span.Length, 0, line.Length - start);
        return line.Substring(start, length);
    }
}

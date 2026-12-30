using System.Text;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Scripting;
using Meep2.Scripting.Templates;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Shared;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// The templates a pipeline renders (render.md): files under the pipeline's folder, named on a module's line, and
/// those written there as <c>liquid'…'</c> or <c>meep'…'</c>. Every template file a line can reach is read and parsed
/// when the pipeline loads, with the partials it renders, so a mistake in one is a load error, and nothing is read
/// while the pipeline runs (Q393, Q405).
/// </summary>
/// <remarks>
/// <para>
/// A file's name is relative to the pipeline's file, and can't be absolute, start with <c>~</c>, or climb out with
/// <c>..</c>, whatever wrote it. It must end in a template's extension, written on the line, so a message can't
/// choose a file that isn't a template, such as <c>secrets.json</c>, which would render as it is. A name with holes,
/// as <c>"mail/{msg.Kind}.html.liquid"</c>, can reach the files its pattern matches, <c>mail/*.html.liquid</c>, where
/// each hole stands for part of one file or folder name.
/// </para>
/// <para>
/// For a pipeline its owner vouches for, every template file must be the owner's alone, as an included file must be
/// (Q320, Q407): one that someone else could change is a load error.
/// </para>
/// </remarks>
internal sealed class TemplateCatalog
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _famNames = new(StringComparer.Ordinal);
    private readonly PipelineSyntax _syntax;
    private readonly bool _ownersAlone;
    private IReadOnlyList<string>? _found;

    /// <param name="syntax">The pipeline, whose file's folder template names start from.</param>
    /// <param name="constants">The pipeline's constants, which Liquid templates read by name.</param>
    /// <param name="ownersAlone">Whether every template file must be the owner's alone, for a pipeline the owner vouches for.</param>
    public TemplateCatalog(PipelineSyntax syntax, IReadOnlyDictionary<string, ConstantValue> constants, bool ownersAlone)
    {
        _syntax = syntax;
        _ownersAlone = ownersAlone;
        Library = new LiquidLibrary(constants.ToDictionary(c => c.Key, c => c.Value.Value, StringComparer.Ordinal));
    }

    /// <summary>The Liquid templates loaded so far, by name relative to the pipeline's folder.</summary>
    public LiquidLibrary Library { get; }

    /// <summary>
    /// The template files loaded, and the folders where a name with holes could find one added later, for watching
    /// them, with a fingerprint of their text, so a pipeline changed into this one takes the new text of a template.
    /// </summary>
    public TemplateFiles Loaded
    {
        get
        {
            var text = new StringBuilder();
            foreach (var (name, template) in Library.Templates.OrderBy(t => t.Key, StringComparer.Ordinal))
                text.Append(name).Append('\0').Append(template.Source.Text).Append('\0');
            var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
            return new TemplateFiles([.. _paths.Values.Order(StringComparer.Ordinal)], [.. _folders.Order(StringComparer.Ordinal)], fingerprint);
        }
    }

    /// <summary>
    /// The ancestors the templates loaded so far read with <c>fam</c> by a name written in full, which the pipeline
    /// counts among its <c>fam.X</c> names (Q448).
    /// </summary>
    public IReadOnlySet<string> FamNames => _famNames;

    /// <summary>
    /// The first template loaded that reads <c>fam</c> by a value, so it could read any ancestor, or null if none does
    /// (Q448).
    /// </summary>
    public string? FamByValueIn { get; private set; }

    /// <summary>Where the module that uses <see cref="FamByValueIn"/> names it.</summary>
    public SourceSpan? FamByValueAt { get; private set; }

    /// <summary>The folder template names start from: the pipeline file's, or null for a pipeline not in a file here.</summary>
    public string? Folder => File.Exists(_syntax.Source.Path) ? Path.GetDirectoryName(Path.GetFullPath(_syntax.Source.Path)) : null;

    /// <summary>
    /// The template a parameter's value means: a file's name, with holes or without, or a template written under the
    /// parameter or on one line.
    /// </summary>
    /// <param name="value">The value as written.</param>
    /// <param name="name">Compiles a name with holes, as the module's other text is compiled.</param>
    /// <param name="label">The module's name, for a template written on its line.</param>
    /// <param name="limits">How long one rendering may take, from the module's <c>timeout=</c> or the pipeline's.</param>
    /// <param name="exposed">What the module's <c>@expose</c> lets a Liquid template read; <paramref name="name"/> compiles the rest with it.</param>
    /// <exception cref="BindException">The value isn't a template, or a template it names can't be used.</exception>
    public Template Resolve(ExpressionSyntax value, Func<ExpressionSyntax, Computed<string>> name, string label, ScriptLimits limits, Exposures exposed) => value switch
    {
        ScriptSyntax { Language: ScriptLanguages.Liquid } inline => Inline(inline, label).For(limits.Timeout, exposed),
        ScriptSyntax { Language: ScriptLanguages.Meep } holes => Holes(holes, name, label),
        ScriptSyntax script => throw new BindException(
            $"{script.Language} is a script's language; Render takes a template, in a file or written as liquid'…' or meep'…'. Run runs scripts.", script.Span),
        LiteralSyntax { Value: string } or TemplateSyntax => FromFiles(value, name, limits, exposed),
        _ => throw new BindException(
            "Render needs a template: a file's name in quotes, as \"morning.md.liquid\", or one written on its line as liquid'…' or meep'…'.", value.Span),
    };

    // A Liquid template written under the parameter or on one line, which makes plain text unless the module says.
    private LiquidTemplate Inline(ScriptSyntax inline, string label)
    {
        var source = new ScriptSource($"{label}'s template", inline.Body.Text, inline.Body.File ?? _syntax.Source.Path, inline.Body.FirstLine);
        try
        {
            return NoteFam(Library.Parse(source, null, "text/plain"), inline.Span);
        }
        catch (ScriptException exception)
        {
            throw new BindException(exception.Message, exception.ScriptLine is { } line ? inline.Body.At(line) : inline.Body.At(1));
        }
    }

    // Counts what a template reads with fam among the pipeline's names (Q448).
    private LiquidTemplate NoteFam(LiquidTemplate template, SourceSpan span)
    {
        _famNames.UnionWith(template.Fam.Names);
        if (template.Fam.ByValue && FamByValueIn is null)
        {
            FamByValueIn = template.Name;
            FamByValueAt = span;
        }
        return template;
    }

    // Meeplang's holes written as meep'…': the text is a template, as a double-quoted string is.
    private Template Holes(ScriptSyntax holes, Func<ExpressionSyntax, Computed<string>> name, string label)
    {
        var start = holes.Body.At(1);
        var diagnostics = new Diagnostics(_syntax.Source.Path) { SpanFile = holes.Body.File };
        var token = new Token(TokenKind.String, holes.Body.Text, start.Line, start.Column - 1, holes.Body.Text.Length + 2, null, holes.Body.File);
        var parsed = TemplateParser.Parse(token, diagnostics);
        if (parsed is null)
        {
            var first = diagnostics.Items.First(d => d.IsError);
            throw new BindException(first.Message, first.Span);
        }
        return new HolesTemplate($"{label}'s template", name(parsed));
    }

    // A template file, or the files a name with holes can reach.
    private FileTemplate FromFiles(ExpressionSyntax value, Func<ExpressionSyntax, Computed<string>> name, ScriptLimits limits, Exposures exposed)
    {
        var parts = TemplateNames.PartsOf(value)!;
        var written = TemplateNames.Written(parts);
        if (TemplateNames.WhyNot(written) is { } why)
            throw new BindException($"{written} can't be a template's name: {why}.", value.Span);
        if (parts[^1] is not TextPart { Text: var last } || !last.EndsWith(LiquidLibrary.Extension, StringComparison.Ordinal))
            throw new BindException($"{written} has to end in {LiquidLibrary.Extension}, written on the line, so a message can only choose a template, not any file.", value.Span);
        if (Folder is not { } folder)
            throw new BindException("Template files are found from the pipeline's own folder, so a pipeline that isn't in a file on this machine can only use templates written on its lines, for now.", value.Span);

        var names = parts.Count == 1 && parts[0] is TextPart only
            ? [only.Text.Replace('\\', '/')]
            : TemplateNames.Reachable(parts, _found ??= TemplateNames.Under(folder));
        if (parts.Count > 1)
            _folders.Add(Path.GetFullPath(TemplateNames.FixedFolder(parts), folder));
        if (names.Count == 0)
            throw new BindException($"{written} matches no template under {folder}.", value.Span);

        var templates = new Dictionary<string, LiquidTemplate>(StringComparer.Ordinal);
        foreach (var file in names)
            templates[file] = Load(folder, file, value.Span).For(limits.Timeout, exposed);
        return new FileTemplate(written, name(value), templates);
    }

    // Reads and parses a template file, and the partials it renders, unless they're loaded already.
    private LiquidTemplate Load(string folder, string name, SourceSpan span, string? renderedBy = null)
    {
        if (Library.Templates.TryGetValue(name, out var loaded))
            return loaded;
        if (TemplateNames.WhyNot(name) is { } why)
            throw new BindException($"{renderedBy} renders {name}, which can't be a template's name: {why}.", span);
        var path = Path.GetFullPath(name, folder);
        if (!File.Exists(path))
        {
            throw new BindException(renderedBy is null
                ? $"There's no template {name} in {folder}."
                : $"{renderedBy} renders {name}, but there's no {name} in {folder}.", span);
        }
        if (_ownersAlone && PrivateFolders.WhyNotUsersAlone(path) is { } notYours)
            throw new BindException($"{name} can't be used, since {notYours}; a pipeline you vouch for uses only templates nobody else can change.", span);
        string text;
        try
        {
            text = MeeplangParser.Text(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BindException($"Couldn't read {name}: {exception.Message}", span);
        }
        LiquidTemplate template;
        try
        {
            template = Library.Parse(new ScriptSource(name, text, path), name, TemplateEscaping.MediaTypeOf(name));
        }
        catch (ScriptException exception)
        {
            throw new BindException(exception.Message, span);
        }
        _paths[name] = path;
        NoteFam(template, span);
        foreach (var partial in template.Partials)
            Load(folder, partial, span, name);
        return template;
    }

    // A template file chosen for each message from those loaded: for a name without holes, always the same one.
    private sealed class FileTemplate(string written, Computed<string> name, IReadOnlyDictionary<string, LiquidTemplate> templates) : Template
    {
        public override string Name => written;

        public override string Language => ScriptLanguages.Liquid;

        public override ValueTask<Rendered> RenderAsync(Message message, TemplateOutput output, CancellationToken cancellationToken)
        {
            var chosen = templates.Count == 1 && name.IsConstant ? templates.Values.First() : Choose(message);
            return chosen.RenderAsync(message, output, cancellationToken);
        }

        private LiquidTemplate Choose(Message message)
        {
            var path = name.Evaluate(message).Replace('\\', '/');
            while (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            if (TemplateNames.WhyNot(path) is { } why)
                throw new EvaluationException($"{path} can't be a template's name: {why}.");
            if (!templates.TryGetValue(path, out var template))
                throw new EvaluationException($"{path} isn't one of the templates {written} matched when the pipeline loaded.");
            return template;
        }
    }

    // Meeplang's holes as a template: the text the pipeline wrote, as it is, and what each hole gave, escaped.
    private sealed class HolesTemplate(string name, Computed<string> text) : Template
    {
        public override string Name => name;

        public override string Language => ScriptLanguages.Meep;

        public override ValueTask<Rendered> RenderAsync(Message message, TemplateOutput output, CancellationToken cancellationToken)
        {
            var mediaType = output.MediaType ?? "text/plain";
            var encoder = TemplateEscaping.For(mediaType, output.Escape);
            var rendered = string.Concat(text.Pieces(message).Select(piece => piece.FromMessage ? encoder.Encode(piece.Text) : piece.Text));
            if (rendered.Length > output.MaxSize)
                throw new InvalidOperationException($"{name} made more than {output.MaxSize:N0} characters; max-size= allows more.");
            return new(new Rendered(rendered, mediaType));
        }
    }
}

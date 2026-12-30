using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Fluid;
using Fluid.Ast;
using Fluid.Parser;
using Fluid.Values;

namespace Meep2.Scripting.Templates;

/// <summary>
/// The Liquid templates a pipeline loaded, each parsed once, by its name relative to the pipeline's folder, so one can
/// render another with <c>{% render "header" %}</c> (Q401). A template can only render one the library holds: a
/// partial is found and checked when the pipeline loads, never read while it runs.
/// </summary>
/// <remarks>
/// A partial's name is relative to the pipeline's folder, as Liquid's are to its templates' folder, and gets
/// <c>.liquid</c> if it doesn't end with it: <c>{% render "parts/header.md" %}</c> is <c>parts/header.md.liquid</c>.
/// </remarks>
public sealed partial class LiquidLibrary : ITemplateFileProvider, ITemplateCache
{
    /// <summary>The extension of a Liquid template's file.</summary>
    public const string Extension = ".liquid";

    // Liquid as Shopify writes it: no functions, which Fluid can add, so a template can't call anything.
    private static readonly FluidParser s_parser = new(new FluidParserOptions { AllowFunctions = false });

    private readonly ConcurrentDictionary<string, LiquidTemplate> _templates = new(StringComparer.Ordinal);

    /// <summary>Makes an empty library, whose templates can read the pipeline's constants by name.</summary>
    /// <param name="constants">The pipeline's <c>const</c>s, by name.</param>
    public LiquidLibrary(IReadOnlyDictionary<string, object?>? constants = null)
    {
        Constants = constants ?? new Dictionary<string, object?>();
        Options = new TemplateOptionsBuilder()
            .WithFileProvider(this)
            .WithTemplateCache(this)
            .WithDefaultFileExtension(Extension)
            .WithMaxRecursion(MaxDepth)
            .WithMaxSteps(MaxSteps)
            .WithJsonSerializerOptions(LiquidJson.Options())
            .Build();
    }

    /// <summary>How deep partials may render partials.</summary>
    public const int MaxDepth = 16;

    /// <summary>How many statements one rendering may run, so a loop that writes nothing still ends.</summary>
    public const int MaxSteps = 10_000_000;

    /// <summary>The pipeline's constants, which every template can read.</summary>
    public IReadOnlyDictionary<string, object?> Constants { get; }

    /// <summary>The templates loaded so far, by name.</summary>
    public IReadOnlyDictionary<string, LiquidTemplate> Templates => _templates;

    internal TemplateOptions Options { get; }

    /// <summary>The name a partial is held by, from the name a template gives it: <c>header</c> is <c>header.liquid</c>.</summary>
    public static string PartialName(string written)
    {
        ArgumentNullException.ThrowIfNull(written);
        var name = written.Replace('\\', '/');
        while (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        return name.EndsWith(Extension, StringComparison.Ordinal) ? name : name + Extension;
    }

    /// <summary>
    /// Parses a template and, when it has a <paramref name="name"/>, keeps it, so others can render it. Its partials
    /// aren't loaded: <see cref="LiquidTemplate.Partials"/> says which it needs.
    /// </summary>
    /// <param name="source">Its text and where it's written.</param>
    /// <param name="name">Its name relative to the pipeline's folder, or null for one written on a module's line.</param>
    /// <param name="mediaType">The media type it makes, unless a module says otherwise.</param>
    /// <exception cref="ScriptException">It isn't valid Liquid, or names a partial by a value rather than in full.</exception>
    public LiquidTemplate Parse(ScriptSource source, string? name, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!s_parser.TryParse(source.Text, out var parsed, out var error))
        {
            var (line, why) = Where(error);
            throw new ScriptException(ScriptFailure.Syntax, $"{source.Where(line)}: {why}", source, line);
        }
        var reads = new Reads();
        foreach (var statement in ((FluidTemplate)parsed).Statements)
            reads.Visit(statement);
        if (reads.PartialByValue)
            throw new ScriptException(ScriptFailure.Syntax, $"{source.Name} renders a partial named by a value; name each in full, as {{% render \"header\" %}}, so it can be found when the pipeline loads.", source);
        var fam = new FamReads([.. reads.Fam.Distinct(StringComparer.Ordinal)], reads.FamByValue);
        var template = new LiquidTemplate(this, source, parsed, [.. reads.Partials.Distinct(StringComparer.Ordinal)], mediaType) { Fam = fam };
        if (name is not null)
            _templates[name] = template;
        return template;
    }

    /// <inheritdoc/>
    ValueTask<TemplateSourceInfo> ITemplateFileProvider.GetFileInfoAsync(string path, TemplateContext context, CancellationToken cancellationToken)
    {
        var name = PartialName(path);
        if (!_templates.TryGetValue(name, out var template))
            throw new InvalidOperationException($"{name} wasn't loaded with the pipeline, so it can't be rendered.");
        var bytes = Encoding.UTF8.GetBytes(template.Source.Text);
        return new(new TemplateSourceInfo(DateTimeOffset.UnixEpoch, _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)), name));
    }

    /// <inheritdoc/>
    bool ITemplateCache.TryGetTemplate(string key, DateTimeOffset lastModified, out IFluidTemplate template)
    {
        if (_templates.TryGetValue(key, out var found))
        {
            template = found.Parsed;
            return true;
        }
        template = null!;
        return false;
    }

    /// <inheritdoc/>
    void ITemplateCache.SetTemplate(string key, DateTimeOffset lastModified, IFluidTemplate template)
    {
        // Every template is parsed when it's loaded; there's nothing to keep.
    }

    // The line Fluid's error is on, and the error without the place, which ScriptSource.Where says in the file's terms.
    private static (int Line, string Why) Where(string error)
    {
        var match = PlaceRegex().Match(error);
        if (!match.Success)
            return (1, error);
        return (int.Parse(match.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture), error.Remove(match.Index, match.Length).Trim().TrimEnd(','));
    }

    [GeneratedRegex(@"\s*at \((?<line>\d+):(?<column>\d+)\)")]
    private static partial Regex PlaceRegex();

    // What a template reads that the pipeline must know of before it runs: the partials it renders or includes, and
    // the ancestors it reads with fam, each by name or by a value.
    private sealed class Reads : AstVisitor
    {
        private static readonly TemplateContext s_reading = new();

        public List<string> Partials { get; } = [];

        public bool PartialByValue { get; private set; }

        public List<string> Fam { get; } = [];

        public bool FamByValue { get; private set; }

        protected override Statement VisitRenderStatement(RenderStatement renderStatement)
        {
            Partials.Add(PartialName(renderStatement.Path));
            return base.VisitRenderStatement(renderStatement);
        }

        protected override Statement VisitIncludeStatement(IncludeStatement includeStatement)
        {
            if (includeStatement.Path is LiteralExpression { Value: StringValue path })
                Partials.Add(PartialName(path.ToStringValue(s_reading)));
            else
                PartialByValue = true;
            return base.VisitIncludeStatement(includeStatement);
        }

        // fam.Weather and fam["Weather"] name an ancestor; fam[msg.Kind], or fam on its own, as in {% for a in fam %},
        // could read any.
        protected override Expression VisitMemberExpression(MemberExpression memberExpression)
        {
            var segments = memberExpression.Segments;
            if (segments.Count > 0 && segments[0] is IdentifierSegment { Identifier: "fam" })
            {
                switch (segments.Count > 1 ? segments[1] : null)
                {
                    case IdentifierSegment { Identifier: var name }:
                        Fam.Add(name);
                        break;
                    case IndexerSegment { Expression: LiteralExpression { Value: StringValue name } }:
                        Fam.Add(name.ToStringValue(s_reading));
                        break;
                    default:
                        FamByValue = true;
                        break;
                }
            }
            return base.VisitMemberExpression(memberExpression);
        }
    }
}

using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Runtime;

namespace Meep2.Meeplang.Loading;

/// <summary>The outcome of loading a pipeline: the pipeline if it loaded, and any problems found.</summary>
/// <param name="Pipeline">The pipeline, ready to run, or null if there were errors.</param>
/// <param name="Diagnostics">Errors and warnings from parsing and loading.</param>
public sealed record LoadResult(Pipeline? Pipeline, IReadOnlyList<Diagnostic> Diagnostics)
{
    /// <summary>Whether the pipeline loaded.</summary>
    public bool Succeeded => Pipeline is not null;
}

/// <summary>
/// Turns a parsed Meeplang file into a pipeline: finds each verb's inflections, fills in parameters, connects
/// modules, and checks expressions against the message types that can reach them.
/// </summary>
public sealed class PipelineLoader(ModuleRegistry registry)
{
    /// <summary>Loads a parsed file. Problems are reported in the result, not thrown.</summary>
    /// <param name="syntax">The parsed file.</param>
    /// <param name="options">Settings for the pipeline; the file's <c>defaults</c> block overrides them.</param>
    public LoadResult Load(PipelineSyntax syntax, PipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(syntax);
        var diagnostics = new Diagnostics(syntax.Source.Path);
        foreach (var diagnostic in syntax.Diagnostics)
            diagnostics.Add(diagnostic);
        if (diagnostics.HasErrors)
            return new LoadResult(null, diagnostics.Items);

        var load = new Load(registry, syntax, diagnostics);
        var pipeline = load.Run(options ?? PipelineOptions.Default);
        return new LoadResult(diagnostics.HasErrors ? null : pipeline, InOrder(diagnostics));
    }

    /// <summary>
    /// Loads a parsed file as far as a builder, knowing which module of it each module line became, so a running
    /// pipeline can be changed into it (goal 4). Null, with the problems, if it doesn't load.
    /// </summary>
    /// <param name="syntax">The file.</param>
    /// <param name="options">The pipeline's options; or null when it's only looked at, so it isn't known what will run it.</param>
    internal WithDiagnostics<LoadedModules> Define(PipelineSyntax syntax, PipelineOptions? options = null)
    {
        var drawn = DefineToDraw(syntax, options);
        return drawn.Errors.Any() ? drawn with { Value = null } : drawn;
    }

    /// <summary>
    /// Loads a parsed file as <see cref="Define"/> does, but gives its modules, with the errors, when all that's wrong is that
    /// messages too sensitive for it would leave somewhere: it mustn't run, and a drawing can show where (sensitivity.md, Q858).
    /// </summary>
    internal WithDiagnostics<LoadedModules> DefineToDraw(PipelineSyntax syntax, PipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(syntax);
        var diagnostics = new Diagnostics(syntax.Source.Path);
        foreach (var diagnostic in syntax.Diagnostics)
            diagnostics.Add(diagnostic);
        LoadedModules? modules = null;
        if (!diagnostics.HasErrors)
        {
            var load = new Load(registry, syntax, diagnostics);
            if (load.Prepare(options ?? Unhosted) || load.OnlyRefused)
                modules = load.Define(load.Options);
        }
        return new(modules, InOrder(diagnostics));
    }

    /// <summary>The options of a pipeline that's only looked at.</summary>
    internal static PipelineOptions Unhosted { get; } = PipelineOptions.Default with { Output = OutputPlace.Undecided };

    // The problems in the order of the lines they're on, each once: every copy Distribute makes of a line has the same.
    private static List<Diagnostic> InOrder(Diagnostics diagnostics) =>
        [.. diagnostics.Items.Distinct().OrderBy(d => d.Span.Line).ThenBy(d => d.Span.Column)];
}

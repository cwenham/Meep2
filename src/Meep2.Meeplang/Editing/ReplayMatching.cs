using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;

namespace Meep2.Meeplang.Editing;

/// <summary>
/// Finds which module of a pipeline stands in for each module a recording recorded messages from, for
/// <c>meep run --replay</c> (record-replay.md, Q435): with <see cref="ModuleMatcher"/>, against the pipeline text the
/// recording's header holds, as a live change matches modules, so a version that renamed or moved a module still gets
/// its input. Modules are numbered as the pipeline runs them, counting from 1, as a recording numbers them.
/// </summary>
public static class ReplayMatching
{
    /// <summary>
    /// For each module of the recorded pipeline's text, by number, the number of the module of <paramref name="next"/>
    /// that matches it. A module with no match isn't in it.
    /// </summary>
    /// <param name="recordedText">The pipeline text the recording's header holds.</param>
    /// <param name="recordedName">The recorded pipeline's name, for its file name.</param>
    /// <param name="next">The pipeline being replayed into.</param>
    public static IReadOnlyDictionary<int, int> Numbers(string recordedText, string? recordedName, PipelineSyntax next)
    {
        ArgumentNullException.ThrowIfNull(recordedText);
        ArgumentNullException.ThrowIfNull(next);

        // The recording's text is only matched, never run, and its includes aren't read: it may have come from elsewhere.
        var recorded = MeeplangParser.Parse(new SourceFile($"{recordedName ?? "recorded"}.meep", recordedText), _ => null);
        var old = Running(recorded);
        var now = Running(next);
        var oldNumbers = Numbered(old);
        var nextNumbers = Numbered(now);
        var numbers = new Dictionary<int, int>();
        foreach (var match in ModuleMatcher.Match(recorded.WithModules(old), next.WithModules(now)))
        {
            if (match.Old is { } was && match.Next is { } becomes
                && oldNumbers.TryGetValue(was, out var from) && nextNumbers.TryGetValue(becomes, out var to))
            {
                numbers[from] = to;
            }
        }
        return numbers;
    }

    /// <summary>
    /// The modules of <paramref name="next"/> that have names, by name, with their numbers: for a recording whose header
    /// has no pipeline text, whose modules can only be matched by name.
    /// </summary>
    public static IReadOnlyDictionary<string, int> NamedNumbers(PipelineSyntax next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var named = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (module, number) in Numbered(Running(next)))
        {
            if (module.Name is { } name)
                named.TryAdd(name, number);
        }
        return named;
    }

    private static IReadOnlyList<ModuleSyntax> Running(PipelineSyntax syntax) => Load.Running(syntax);

    // The modules in the order the pipeline runs them, numbered from 1 as ModuleInfo numbers them.
    private static Dictionary<ModuleSyntax, int> Numbered(IReadOnlyList<ModuleSyntax> modules)
    {
        var numbers = new Dictionary<ModuleSyntax, int>(ReferenceEqualityComparer.Instance);
        void Walk(IReadOnlyList<ModuleSyntax> list)
        {
            foreach (var module in list)
            {
                numbers[module] = numbers.Count + 1;
                Walk(module.Children);
            }
        }
        Walk(modules);
        return numbers;
    }
}

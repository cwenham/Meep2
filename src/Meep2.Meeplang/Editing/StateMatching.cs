using Meep2.Codec.State;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Runtime;

namespace Meep2.Meeplang.Editing;

/// <summary>
/// Maps a pipeline's saved state to the modules of its text now (state-store.md, Q418): with <see cref="ModuleMatcher"/>,
/// against the text the snapshot was saved from and the files it included then, as a live change matches modules. A
/// module in a branch Distribute copies keeps its state only while the number of copies is the same, since its keys
/// would otherwise be in the wrong copy.
/// </summary>
public static class StateMatching
{
    /// <summary><paramref name="settings"/> for <paramref name="syntax"/>: its included files to save, and how to match saved state to it.</summary>
    public static StateSettings For(StateSettings settings, PipelineSyntax syntax)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(syntax);
        var includes = new Dictionary<string, string>(StringComparer.Ordinal);
        void Gather(PipelineSyntax file)
        {
            foreach (var included in file.Included)
            {
                if (includes.TryAdd(included.Source.Path, included.Source.Text))
                    Gather(included);
            }
        }
        Gather(syntax);
        return settings with { Includes = includes, Match = header => Matches(header, syntax) };
    }

    /// <summary>Which module of <paramref name="next"/> each module of the saved text is, by number.</summary>
    public static StateMatches Matches(StateHeader saved, PipelineSyntax next)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(next);
        if (saved.Text is not { } text)
            return StateMatches.None;

        // The saved text is only matched, never run; its includes are the ones saved with it.
        var old = MeeplangParser.Parse(new SourceFile(next.Source.Path, text), path => saved.Includes.GetValueOrDefault(path));
        var oldModules = Load.Running(old);
        var nextModules = Load.Running(next);
        var oldNumbers = Numbered(oldModules);
        var nextNumbers = Numbered(nextModules);
        var numbers = new Dictionary<int, StateMatch>();
        foreach (var match in ModuleMatcher.Match(old.WithModules(oldModules), next.WithModules(nextModules)))
        {
            if (match.Old is { } was && match.Next is { } becomes
                && oldNumbers.TryGetValue(was, out var from) && nextNumbers.TryGetValue(becomes, out var to)
                && from.Copies == to.Copies)
            {
                numbers[from.Number] = new StateMatch(to.Number, AsItWas: match.By == MatchedBy.Name || !match.ParametersChanged);
            }
        }
        return new StateMatches(numbers, oldNumbers.Where(m => IsLocal(m.Key)).Select(m => m.Value.Number).ToHashSet());
    }

    private static bool IsLocal(ModuleSyntax module) =>
        module.Modifiers.Any(m => m is { Name: "state", Value: NameSyntax { Name: "local" } });

    // The modules in the order the pipeline runs them, numbered from 1, each with how many copies the Distributes above
    // it make, as "4" or "4x2" for one inside another.
    private static Dictionary<ModuleSyntax, (int Number, string Copies)> Numbered(IReadOnlyList<ModuleSyntax> modules)
    {
        var numbers = new Dictionary<ModuleSyntax, (int, string)>(ReferenceEqualityComparer.Instance);
        void Walk(IReadOnlyList<ModuleSyntax> list, string copies)
        {
            foreach (var module in list)
            {
                numbers[module] = (numbers.Count + 1, copies);
                var below = module.Verb == "Distribute" && module.Plugin is null && module.Positional is { } count
                    ? $"{copies}x{ExpressionText.Of(count)}"
                    : copies;
                Walk(module.Children, below);
            }
        }
        Walk(modules, "");
        return numbers;
    }
}

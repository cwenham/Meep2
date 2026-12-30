using Meep2.Meeplang.Compilation;
using Meep2.SDK.Messages;
using Meep2.Security;

namespace Meep2.Meeplang.Loading;

/// <summary>Reads the name of a level of sensitivity where a line gives one: <c>@sensitivity=compromising</c>, <c>Mark classified</c>.</summary>
public static class LevelNames
{
    /// <summary>The level <paramref name="written"/> names, bare or in quotes, in any case; or null, with why not.</summary>
    public static Sensitivity? Read(string written, out string whyNot)
    {
        whyNot = "";
        var name = written.Trim().Trim('"', '\'');
        if (Choices.TryRead(typeof(Sensitivity), name, out var level))
            return (Sensitivity)level;

        // Kept free, in case a level can one day say who it's for as well (Q857).
        whyNot = name.Contains('/', StringComparison.Ordinal)
            ? $"{name} isn't a level: a level's name has no / in it. The levels are {All}."
            : $"{(name.Length == 0 ? "Empty text" : name)} isn't a level. The levels are {All}.{Suggestions.For(name, Choices.Names(typeof(Sensitivity)))}";
        return null;
    }

    /// <summary>
    /// The level <paramref name="written"/> names, as one whose messages, and errors about them, can be shown (Q846, Q847):
    /// a level at which they're hidden unless asked for, but not grave, whose never are. Or null, with why not.
    /// </summary>
    public static Sensitivity? ReadRevealed(string written, out string whyNot)
    {
        if (Read(written, out whyNot) is not { } level)
            return null;
        whyNot = level switch
        {
            Sensitivity.Grave => "Nothing shows a grave message, or the text of errors about one. The most that can be revealed is classified.",
            Sensitivity.Benign or Sensitivity.Unmarked => $"What's {SensitivityLevels.NameOf(level)} is always shown. Reveal delicate, compromising or classified.",
            _ => "",
        };
        return whyNot.Length == 0 ? level : null;
    }

    /// <summary>
    /// The level <paramref name="written"/> names, as one that what a module makes can be lowered to (Q842): one that says
    /// something and that there's a level above to lower from. Or null, with why not.
    /// </summary>
    public static Sensitivity? ReadLowered(string written, out string whyNot)
    {
        if (Read(written, out whyNot) is not { } level)
            return null;
        whyNot = level switch
        {
            Sensitivity.Unmarked => "Unmarked means nobody has said how sensitive a message is, and @lower is you saying so. If nothing in it is sensitive, say benign.",
            Sensitivity.Classified or Sensitivity.Grave => $"Only a grave message {(level == Sensitivity.Grave ? "is as sensitive as that" : "is more sensitive than classified")}, and nothing lowers one, so @lower={SensitivityLevels.NameOf(level)} would do nothing.",
            _ => "",
        };
        return whyNot.Length == 0 ? level : null;
    }

    /// <summary>
    /// The level <paramref name="written"/> names, as the most sensitive message a module may let out of the pipeline (Q849):
    /// any but grave, which nothing lets out (Q851). Or null, with why not.
    /// </summary>
    public static Sensitivity? ReadCleared(string written, out string whyNot)
    {
        if (Read(written, out whyNot) is not { } level)
            return null;
        if (level != Sensitivity.Grave)
            return level;
        whyNot = "Nothing lets a grave message out of the pipeline. The most that @clear can let out is classified.";
        return null;
    }

    /// <summary>
    /// The level <paramref name="written"/> names, as one a database or files can be marked (Q937): any that says
    /// something of them. Or null, with why not.
    /// </summary>
    public static Sensitivity? ReadMarked(string written, out string whyNot)
    {
        if (Read(written, out whyNot) is not { } level)
            return null;
        whyNot = PlaceMark.WhyNot(level);
        return whyNot.Length == 0 ? level : null;
    }

    private static string All => string.Join(", ", Choices.Names(typeof(Sensitivity)));
}

using Meep2.Meeplang.Loading;
using Meep2.SDK.Messages;

namespace Meep2.Cli;

/// <summary>
/// <c>--reveal=&lt;level&gt;</c>, which asks to see what's hidden of messages up to that level (sensitivity.md, Q846, Q847):
/// for errors, in <c>meep run</c> and <c>meep daemon run</c>, and for content, in <c>meep tap</c>, <c>meep state show</c>
/// and <c>meep machines</c>. It's never the default, so nothing private is shown by surprise while sharing a screen.
/// </summary>
internal static class RevealOption
{
    /// <summary>The level a name after <c>--reveal</c> is, or null, having said why not.</summary>
    public static Sensitivity? Read(string? name, TextWriter error)
    {
        var whyNot = "--reveal needs a level, as in --reveal=compromising.";
        if (name is not null && LevelNames.ReadRevealed(name, out whyNot) is { } level)
            return level;
        error.WriteLine(whyNot);
        return null;
    }

    /// <summary>
    /// Takes <c>--reveal=&lt;level&gt;</c>, or <c>--reveal &lt;level&gt;</c>, out of a command's words. Unmarked if it isn't
    /// there, or null, having said why, if it isn't a level.
    /// </summary>
    public static Sensitivity? Take(List<string> words, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(words);
        var at = words.FindIndex(word => word == "--reveal" || word.StartsWith("--reveal=", StringComparison.Ordinal));
        if (at < 0)
            return Sensitivity.Unmarked;
        var separate = words[at] == "--reveal";
        var name = separate ? words.ElementAtOrDefault(at + 1) : words[at]["--reveal=".Length..];
        words.RemoveRange(at, separate && name is not null ? 2 : 1);
        return Read(name, error);
    }

    /// <summary>What to say of the first thing hidden at a level: how to see it, if it can be seen.</summary>
    public static string Hint(string level) => level == SensitivityLevels.NameOf(Sensitivity.Grave)
        ? "Grave messages are never shown."
        : $"What's in {level} messages is hidden. To see it, add --reveal={level}.";
}

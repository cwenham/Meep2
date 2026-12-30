using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// How sensitive the messages at a module can be, as far as the loader can tell (sensitivity.md, Q858): what its line, its
/// verb and the lines above it say. A message can come in more sensitive than that from another pipeline.
/// </summary>
/// <param name="Taken">The most sensitive message that can reach it; benign for a source, which none does.</param>
/// <param name="From">What makes messages that sensitive, as <c>Fetch on line 3</c>; or empty.</param>
/// <param name="Made">The most sensitive message it can make or pass on.</param>
public sealed record ModuleLevels(Sensitivity Taken, string From, Sensitivity Made)
{
    /// <summary>For a module in a pipeline where nothing says how sensitive anything is.</summary>
    public static ModuleLevels Unmarked { get; } = new(Sensitivity.Unmarked, "", Sensitivity.Unmarked);

    /// <summary>Whether anything at it is more sensitive than usual, so it's worth pointing out.</summary>
    public bool AreMarked => Taken > Sensitivity.Unmarked || Made > Sensitivity.Unmarked;

    /// <summary>As a sentence: <c>Sensitivity: it takes messages up to compromising, from Fetch on line 3, and what it makes is up to benign.</c></summary>
    public override string ToString()
    {
        var (taken, made) = (SensitivityLevels.NameOf(Taken), SensitivityLevels.NameOf(Made));
        if (Taken <= Sensitivity.Unmarked)
            return Made == Taken || !AreMarked ? $"Sensitivity: {made}." : $"Sensitivity: what it makes is up to {made}.";
        var from = From.Length > 0 ? $", from {From}" : "";
        return Made == Taken
            ? $"Sensitivity: up to {taken}{from}."
            : $"Sensitivity: it takes messages up to {taken}{from}, and what goes on from it is up to {made}.";
    }
}

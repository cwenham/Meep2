namespace Meep2.Scripting.Templates;

/// <summary>
/// The ancestors a template reads with <c>fam</c>: those it names in full, as <c>fam.Weather</c> or
/// <c>fam["Weather"]</c>, and whether it reads any other way, as <c>fam[msg.Kind]</c> or <c>{% for a in fam %}</c>,
/// which could reach any of them (record-replay.md, Q448).
/// </summary>
/// <param name="Names">The names it reads by.</param>
/// <param name="ByValue">Whether it reads <c>fam</c> other than by a name written in full.</param>
public sealed record FamReads(IReadOnlyList<string> Names, bool ByValue)
{
    /// <summary>A template that doesn't read <c>fam</c>.</summary>
    public static FamReads None { get; } = new([], false);
}

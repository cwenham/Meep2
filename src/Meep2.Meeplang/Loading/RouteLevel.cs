using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// How sensitive the messages on a link between two modules can be, as far as the loader can tell, for a drawing's lines
/// (sensitivity.md, Q858). <see cref="ModuleLevels"/> says it of a module.
/// </summary>
/// <param name="Level">The most sensitive message it can carry.</param>
/// <param name="Refused">
/// Why the pipeline can't load, if what the link carries is on its way to a line that would always refuse it; or empty.
/// </param>
public sealed record RouteLevel(Sensitivity Level, string Refused = "")
{
    /// <summary>For a link in a pipeline where nothing says how sensitive anything is.</summary>
    public static RouteLevel Unmarked { get; } = new(Sensitivity.Unmarked);
}

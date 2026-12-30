using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// For the parameters of an inflection that raises how sensitive the messages it passes on are, as Mark's do, so the
/// loader knows what level goes on from it (sensitivity.md, Q852).
/// </summary>
public interface IMarkingParameters
{
    /// <summary>The level messages are raised to.</summary>
    Sensitivity Level { get; }

    /// <summary>Whether every message is raised, rather than only those that meet a condition.</summary>
    bool MarksAll { get; }
}

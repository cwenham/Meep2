using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.SDK.Messages;

/// <summary>
/// The members of more sensitive ancestors that a line says are fit to use with its messages:
/// <c>@expose="fam.Transcript.project fam.Transcript.file"</c> (sensitivity.md, Q843). It's a promise only the pipeline's
/// author can make, as <c>@lower</c> is, so it needs the same permission,
/// <see cref="MeepPermissions.SensitivityLower"/>, for the ancestor's level.
/// </summary>
/// <example>
/// <code>
/// var exposures = new Exposures([["Transcript", "project"], ["Transcript", "file"]]);
/// exposures.Of("Transcript").Member("project").IsWhole; // true
/// exposures.Of("Transcript").Member("text").IsNothing;  // true
/// </code>
/// </example>
public sealed class Exposures
{
    private readonly ExposedPart _modules;

    /// <param name="members">Each member exposed: the name <c>fam</c> finds the ancestor by, then the member's, and any inside it.</param>
    public Exposures(IEnumerable<IReadOnlyList<string>> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        _modules = ExposedPart.Of([.. members]);
    }

    /// <summary>A line without <c>@expose</c>.</summary>
    public static Exposures None { get; } = new([]);

    /// <summary>Whether it exposes nothing.</summary>
    public bool IsNone => _modules.IsNothing;

    /// <summary>What's exposed of the ancestor <c>fam</c> finds by <paramref name="name"/>.</summary>
    public ExposedPart Of(string name) => _modules.Member(name);

    /// <summary>Whether <c>fam.name</c> followed by <paramref name="members"/> reads something exposed, or part of it.</summary>
    public bool Covers(string name, IEnumerable<string> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var part = Of(name);
        foreach (var member in members)
        {
            if (part.IsWhole || part.IsNothing)
                break;
            part = part.Member(member);
        }
        return part.IsWhole;
    }

    /// <summary>
    /// Refuses to expose anything of <paramref name="ancestor"/> to <paramref name="message"/> if the ancestor is more
    /// sensitive and the pipeline may not say it's fit.
    /// </summary>
    /// <param name="message">The message it's read from.</param>
    /// <param name="ancestor">The ancestor.</param>
    /// <param name="written">How the pipeline reaches it, as in <c>fam.Transcript</c>.</param>
    /// <exception cref="EvaluationException">The ancestor is grave, or the pipeline doesn't hold the permission for its level.</exception>
    public void Demand(Message message, Message ancestor, string written)
    {
        if (AncestorReads.Allows(message, ancestor))
            return;
        if (ancestor.Sensitivity == Sensitivity.Grave)
            throw AncestorReads.Refused(message, ancestor, written);
        if (WhyNotHeld(ancestor.Sensitivity) is { } why)
            throw new EvaluationException($"{written} is {SensitivityLevels.NameOf(ancestor.Sensitivity)}, and @expose can't use any of it here: {why}");
    }

    /// <summary>
    /// Why the pipeline the line is in may not lower a message of a level, or null if it may. The runtime sets it as the
    /// line's module joins a pipeline; until then nothing says that it may.
    /// </summary>
    internal Func<Sensitivity, string?> WhyNotHeld { private get; set; } = _ => $"nothing says it holds {MeepPermissions.SensitivityLower}.";
}

/// <summary>How much of an ancestor, or of a member of one, a line exposes (<see cref="Exposures"/>): all of it, none, or some of its members.</summary>
public sealed class ExposedPart
{
    private readonly Dictionary<string, ExposedPart> _members;

    private ExposedPart(bool isWhole, Dictionary<string, ExposedPart>? members = null)
    {
        IsWhole = isWhole;
        _members = members ?? [];
    }

    /// <summary>All of it.</summary>
    public static ExposedPart Whole { get; } = new(isWhole: true);

    /// <summary>None of it.</summary>
    public static ExposedPart Nothing { get; } = new(isWhole: false);

    /// <summary>Whether all of it is exposed.</summary>
    public bool IsWhole { get; }

    /// <summary>Whether none of it is.</summary>
    public bool IsNothing => !IsWhole && _members.Count == 0;

    /// <summary>How much of one of its members is exposed.</summary>
    public ExposedPart Member(string name) => IsWhole ? Whole : _members.GetValueOrDefault(name, Nothing);

    /// <summary>What a set of paths exposes: a path that ends here exposes all of it.</summary>
    internal static ExposedPart Of(IReadOnlyList<IReadOnlyList<string>> paths) =>
        paths.Count == 0 ? Nothing
        : paths.Any(path => path.Count == 0) ? Whole
        : new(isWhole: false, paths.GroupBy(path => path[0], StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => Of([.. same.Select(path => (IReadOnlyList<string>)[.. path.Skip(1)])]), StringComparer.Ordinal));
}

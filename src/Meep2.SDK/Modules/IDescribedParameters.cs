namespace Meep2.SDK.Modules;

/// <summary>
/// Parameters that can say in plain words what they mean, for the editor's hover, <c>meep check</c> and the pipeline
/// drawing, as Interval's schedule shows the next times it will tick (interval-calendar.md, Q745).
/// </summary>
public interface IDescribedParameters
{
    /// <summary>A short form for a drawing's box, such as "07:00 Mon–Fri", or null for none.</summary>
    string? Summary => null;

    /// <summary>Sentences on what the parameters mean as of now, each of its own, such as the next times it will tick.</summary>
    /// <param name="context">The clock, and the pipeline's settings, to describe them by.</param>
    IEnumerable<string> Notes(DescriptionContext context) => [];
}

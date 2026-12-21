namespace Meep2.SDK.Modules;

/// <summary>
/// What a module's parameters are described against (<see cref="IDescribedParameters.Notes"/>): the clock, and the
/// pipeline's settings that change what they mean.
/// </summary>
/// <param name="Time">The clock, and its time zone, to describe them by.</param>
public sealed record DescriptionContext(TimeProvider Time)
{
    /// <summary>The day weeks start on, as <c>week-start</c> under <c>defaults</c> says: Monday unless set (Q789).</summary>
    public DayOfWeek WeekStart { get; init; } = DayOfWeek.Monday;
}

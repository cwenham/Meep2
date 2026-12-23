namespace Meep2.SDK.Modules;

/// <summary>
/// A parameter type that takes a duration written in Meeplang, such as <c>5m</c>, as well as its own text, and is told
/// how the duration was written, as Interval's schedule is: <c>Interval 07:00</c> is a mistake for <c>"07:00"</c>
/// (interval-calendar.md, Q734).
/// </summary>
/// <typeparam name="TSelf">The parameter type.</typeparam>
public interface IReadsDuration<out TSelf>
    where TSelf : IReadsDuration<TSelf>
{
    /// <summary>The value for a duration.</summary>
    /// <param name="duration">The duration.</param>
    /// <param name="written">How it was written in the pipeline, such as <c>5m</c> or <c>07:00</c>.</param>
    /// <exception cref="FormatException">It can't be taken; the message says why.</exception>
    static abstract TSelf FromDuration(TimeSpan duration, string written);
}

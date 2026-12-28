namespace Meep2.SDK.Scheduling;

/// <summary>A week that starts on the day a pipeline says, as <c>week-start</c> under <c>defaults</c> does (Q789).</summary>
public static class Week
{
    /// <summary>
    /// How many days into the week a day is: 0 for the day it starts on, 6 for its last. .NET's own numbers always
    /// start on Sunday, so compare these to put days in order (enums.md, Q929).
    /// </summary>
    /// <param name="day">The day.</param>
    /// <param name="start">The day weeks start on, as in <see cref="Modules.ModuleContext.WeekStart"/>.</param>
    public static int PlaceOf(DayOfWeek day, DayOfWeek start) => ((int)day - (int)start + 7) % 7;
}

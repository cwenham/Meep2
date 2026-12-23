namespace Meep2.SDK.Scheduling;

/// <summary>
/// A time zone named in a pipeline, as <c>zone=UTC</c> or <c>zone="Europe/London"</c> (interval-calendar.md, Q738).
/// </summary>
public sealed class Zone : IParsable<Zone>
{
    private Zone(string name, TimeZoneInfo info)
    {
        Name = name;
        Info = info;
    }

    /// <summary>The name it was given by.</summary>
    public string Name { get; }

    /// <summary>The zone.</summary>
    public TimeZoneInfo Info { get; }

    /// <summary>The zone called <paramref name="s"/>, such as Europe/London or UTC.</summary>
    /// <exception cref="FormatException">There's no zone by that name.</exception>
    public static Zone Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        try
        {
            return new Zone(s, TimeZoneInfo.FindSystemTimeZoneById(s));
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new FormatException($"There's no time zone called {s}. Name one as Europe/London or America/New_York are, or UTC.", exception);
        }
    }

    /// <inheritdoc/>
    public static bool TryParse(string? s, IFormatProvider? provider, out Zone result)
    {
        result = null!;
        if (s is null)
            return false;
        try
        {
            result = Parse(s, provider);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

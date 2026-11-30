namespace Meep2.SDK.Modules;

/// <summary>How long a script may run for each message, and how much memory it may use (Q336, Q341).</summary>
/// <param name="Timeout">How long one run may take.</param>
/// <param name="Memory">How many bytes a script's state may hold, its code and data together.</param>
public sealed record ScriptLimits(TimeSpan Timeout, long Memory)
{
    /// <summary>The smallest memory limit, below which Lua's own libraries wouldn't fit.</summary>
    public const long LeastMemory = 1024 * 1024;

    /// <summary>A second and 16 MB, unless the pipeline or the verb says otherwise.</summary>
    public static ScriptLimits Default { get; } = new(TimeSpan.FromSeconds(1), 16 * 1024 * 1024);

    /// <summary>The ceilings a daemon puts on what a pipeline may ask for, unless its settings say otherwise (Q342).</summary>
    public static ScriptLimits Ceiling { get; } = new(TimeSpan.FromSeconds(10), 256 * 1024 * 1024);

    /// <summary>Why these limits can't be used, or are more than <paramref name="ceiling"/> allows, or null if they're fine.</summary>
    public string? WhyNot(ScriptLimits ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        if (Timeout <= TimeSpan.Zero)
            return "A script's time limit must be more than nothing.";
        if (Memory < LeastMemory)
            return $"A script's memory limit must be at least {LeastMemory / (1024 * 1024)} MB.";
        if (Timeout > ceiling.Timeout)
            return $"A script may run for at most {ceiling.Timeout.TotalSeconds:0.###} s on this machine, not {Timeout.TotalSeconds:0.###} s.";
        if (Memory > ceiling.Memory)
            return $"A script may use at most {ceiling.Memory / (1024 * 1024)} MB on this machine, not {Memory / (1024 * 1024)} MB.";
        return null;
    }
}

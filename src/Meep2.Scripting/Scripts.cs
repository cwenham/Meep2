namespace Meep2.Scripting;

/// <summary>A script's text and where it came from, so its errors can name the line of the file it's written on.</summary>
/// <param name="Name">What to call it in errors: its name, or the parameter it's the value of.</param>
/// <param name="Text">Its text.</param>
/// <param name="File">The file it's written in, if known.</param>
/// <param name="FirstLine">The line of that file its first line is on.</param>
public sealed record ScriptSource(string Name, string Text, string? File = null, int FirstLine = 1)
{
    /// <summary>The line of the file a line of the script is on, counting both from 1.</summary>
    public int FileLine(int scriptLine) => FirstLine + Math.Max(scriptLine, 1) - 1;

    /// <summary>Where a line of the script is, for people: "NoteTitle, at notes.meep line 12".</summary>
    public string Where(int scriptLine) =>
        File is null ? $"{Name}, at line {FileLine(scriptLine)}" : $"{Name}, at {Path.GetFileName(File)} line {FileLine(scriptLine)}";
}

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

/// <summary>What went wrong with a script.</summary>
public enum ScriptFailure
{
    /// <summary>Its text isn't valid in its language.</summary>
    Syntax,

    /// <summary>It raised an error while running.</summary>
    Runtime,

    /// <summary>It ran for longer than its time limit.</summary>
    Timeout,

    /// <summary>It needed more memory than its limit.</summary>
    Memory,

    /// <summary>It returned something Meep can't make a message from, such as a function.</summary>
    Result,
}

/// <summary>A script that couldn't be compiled, or failed while it ran, saying where in the file.</summary>
public sealed class ScriptException : Exception
{
    /// <summary>Makes one.</summary>
    public ScriptException(ScriptFailure failure, string message, ScriptSource source, int? scriptLine = null)
        : base(message)
    {
        Failure = failure;
        Script = source;
        ScriptLine = scriptLine;
    }

    /// <summary>Makes one with only a message, as exceptions must have.</summary>
    public ScriptException(string message) : base(message) => Script = new ScriptSource("script", "");

    /// <summary>Makes one with only a message and what caused it, as exceptions must have.</summary>
    public ScriptException(string message, Exception innerException) : base(message, innerException) => Script = new ScriptSource("script", "");

    /// <summary>Makes one with nothing, as exceptions must have.</summary>
    public ScriptException() : this("The script failed.") { }

    /// <summary>What kind of failure it was.</summary>
    public ScriptFailure Failure { get; }

    /// <summary>The script.</summary>
    public ScriptSource Script { get; }

    /// <summary>The line of the script it happened on, if known; <see cref="ScriptSource.FileLine"/> gives the file's.</summary>
    public int? ScriptLine { get; }
}

namespace Meep2.SDK.Modules;

/// <summary>
/// A parameter's text couldn't be read, with where in the text the trouble is, so the loader can underline that word
/// rather than the whole value (interval-calendar.md, Q745). Throw it from a parameter type's <c>Parse</c>.
/// </summary>
public sealed class TextFormatException : FormatException
{
    /// <summary>The text couldn't be read, at the characters given.</summary>
    /// <param name="message">What's wrong, and what would be right, as a sentence.</param>
    /// <param name="start">Where the trouble starts in the text, counting from 0.</param>
    /// <param name="length">How many characters it covers; at least 1, or 0 at the end of the text.</param>
    public TextFormatException(string message, int start, int length)
        : base(message)
    {
        Start = start;
        Length = length;
    }

    /// <summary>The text couldn't be read, as a whole.</summary>
    public TextFormatException(string message)
        : this(message, 0, -1)
    {
    }

    /// <summary>Not used: say what's wrong, and where.</summary>
    public TextFormatException()
        : this("The text can't be read.")
    {
    }

    /// <summary>Not used: say what's wrong, and where.</summary>
    public TextFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
        Length = -1;
    }

    /// <summary>Where the trouble starts in the text, counting from 0.</summary>
    public int Start { get; }

    /// <summary>How many characters it covers, or -1 when it's the whole text.</summary>
    public int Length { get; }
}

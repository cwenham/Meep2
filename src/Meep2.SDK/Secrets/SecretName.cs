using System.Diagnostics.CodeAnalysis;

namespace Meep2.SDK.Secrets;

/// <summary>
/// A secret's name: what a pipeline writes in <c>secret="deepseek"</c>, and what the vault stores it under.
/// </summary>
/// <remarks>
/// A name is one to 64 characters: letters, digits, <c>.</c>, <c>-</c> and <c>_</c>, starting with a letter or a
/// digit. Names are compared without case, and kept in lower case, so <c>DeepSeek</c> and <c>deepseek</c> are the
/// same secret.
/// </remarks>
public sealed record SecretName : IParsable<SecretName>
{
    /// <summary>Makes a secret's name. Throws <see cref="FormatException"/> if it isn't one.</summary>
    public SecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (WhyNotName(name) is { } why)
            throw new FormatException($"\"{name}\" can't be a secret's name: {why}.");
        Value = name.ToLowerInvariant();
    }

    /// <summary>The name, in lower case.</summary>
    public string Value { get; }

    /// <summary>Reads a secret's name. Throws <see cref="FormatException"/> if it isn't one.</summary>
    public static SecretName Parse(string text) => new(text);

    /// <inheritdoc/>
    public static SecretName Parse(string text, IFormatProvider? provider) => new(text);

    /// <summary>Reads a secret's name, or returns false if it isn't one.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [MaybeNullWhen(false)] out SecretName name)
    {
        name = null;
        if (text is null || WhyNotName(text) is not null)
            return false;
        name = new SecretName(text);
        return true;
    }

    /// <inheritdoc/>
    public static bool TryParse(string? text, IFormatProvider? provider, [MaybeNullWhen(false)] out SecretName name) =>
        TryParse(text, out name);

    /// <summary>The name, in lower case.</summary>
    public override string ToString() => Value;

    private static string? WhyNotName(string name)
    {
        if (name.Length is 0 or > 64)
            return "it's empty, or longer than 64 characters";
        if (!char.IsAsciiLetterOrDigit(name[0]))
            return "it must start with a letter or a digit";
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return "it may only have letters, digits, ., - and _";
        return null;
    }
}

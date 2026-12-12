namespace Meep2.Secrets;

/// <summary>What to record about a secret besides its value: where it came from and who may use it.</summary>
public sealed record SecretMetadata
{
    /// <summary>What it's for, such as <c>deepseek</c>, or null if the person who stored it didn't say.</summary>
    public string? Provider { get; init; }

    /// <summary>
    /// Who may use it: <c>*</c>, <c>pipeline:name</c> or <c>plugin:name</c> entries. Empty means nobody until it's
    /// allowed.
    /// </summary>
    public IReadOnlyList<string> Allow { get; init; } = [];
}

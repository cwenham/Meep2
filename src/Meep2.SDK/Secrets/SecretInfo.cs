namespace Meep2.SDK.Secrets;

/// <summary>
/// What the vault knows about a secret without opening it: its name, where it came from, when it was made and
/// changed, and who may use it.
/// </summary>
/// <param name="Name">The secret's name, in lower case.</param>
/// <param name="Provider">What it's for, such as <c>deepseek</c>, if the person who stored it said.</param>
/// <param name="Created">When it was first stored.</param>
/// <param name="Updated">When its value or allow-list last changed.</param>
/// <param name="Allowed">
/// Who may use it: <c>*</c>, <c>pipeline:name</c> or <c>plugin:name</c> entries. Empty means nobody until it's
/// allowed.
/// </param>
public sealed record SecretInfo(
    string Name,
    string? Provider,
    DateTimeOffset Created,
    DateTimeOffset Updated,
    IReadOnlyList<string> Allowed);

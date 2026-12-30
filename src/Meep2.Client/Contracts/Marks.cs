namespace Meep2.Client;

/// <summary>
/// What the marks on databases and files (<c>meep mark</c>, sensitivity.md, Q937) do to a running pipeline: the problems that
/// loading it would find with them, and wouldn't without.
/// </summary>
/// <param name="Pipeline">The pipeline's name.</param>
/// <param name="Problems">Each problem with its place, as <c>file(line,column): error: …</c>.</param>
public sealed record MarkEffects(string Pipeline, IReadOnlyList<string> Problems);

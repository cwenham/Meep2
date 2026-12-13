namespace Meep2.Secrets;

/// <summary>Who is asking for a secret: a pipeline, a plugin, or both.</summary>
/// <param name="Pipeline">The pipeline's name, such as <c>newsletter</c>, or null when no pipeline is asking.</param>
/// <param name="Plugin">The plugin's name, such as <c>Meep.Agents</c>, or null when no plugin is asking.</param>
public readonly record struct SecretUse(string? Pipeline = null, string? Plugin = null);

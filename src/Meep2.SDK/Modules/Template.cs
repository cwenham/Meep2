using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// A template a verb renders for each message, prepared when the pipeline loads: a file named on the verb's line,
/// as in <c>Render "morning.md.liquid"</c> or <c>Render "mail/{msg.Kind}.html.liquid"</c>, or one written there, as
/// <c>liquid'…'</c> or <c>meep'…'</c>. A parameter of this type takes one.
/// </summary>
/// <remarks>
/// A template only reads the message: it can't fetch, write or call anything, so rendering needs no permission of
/// its own (render.md, Q403).
/// </remarks>
public abstract class Template
{
    /// <summary>What it's called in errors: its file, or for one written on a module's line, the module's.</summary>
    public abstract string Name { get; }

    /// <summary>The language it's written in: <c>liquid</c>, or <c>meep</c> for Meeplang's holes.</summary>
    public abstract string Language { get; }

    /// <summary>Renders it for a message.</summary>
    /// <param name="message">The message, which the template reads as <c>msg</c>.</param>
    /// <param name="output">What to make: its media type, whether to escape values, and how much it may be.</param>
    /// <param name="cancellationToken">Stops rendering.</param>
    /// <exception cref="EvaluationException">The message chose a template that isn't one the pipeline loaded.</exception>
    /// <exception cref="Exception">The template failed, ran out of time, or made more than it may.</exception>
    public abstract ValueTask<Rendered> RenderAsync(Message message, TemplateOutput output, CancellationToken cancellationToken);
}

/// <summary>What a module asks a <see cref="Template"/> to make.</summary>
public sealed record TemplateOutput
{
    /// <summary>The largest text it may make unless a module says, in characters: 1 MiB.</summary>
    public const int DefaultMaxSize = 1024 * 1024;

    /// <summary>
    /// The media type to make, such as <c>text/html</c>; null for the one the template's file name gives, as
    /// <c>report.html.liquid</c> gives <c>text/html</c>, or <c>text/plain</c> for one written on a module's line.
    /// </summary>
    public string? MediaType { get; init; }

    /// <summary>
    /// Whether values written into the output are escaped for its media type (Q398). Only a pipeline's author who
    /// knows what the messages hold should turn it off.
    /// </summary>
    public bool Escape { get; init; } = true;

    /// <summary>The most it may make, in characters.</summary>
    public int MaxSize { get; init; } = DefaultMaxSize;
}

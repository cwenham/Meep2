using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Renders a template for each message and emits the text it makes, with its media type, as a <see cref="Rendered"/>
/// message. In Meeplang: <c>Render "morning.md.liquid"</c>, <c>Render "mail/{msg.Kind}.html.liquid"</c>, or a template
/// written on the line, as <c>Render liquid'{{ msg.Name }} is here'</c> or <c>Render meep'{msg.Name} is here'</c>.
/// </summary>
/// <remarks>
/// <para>
/// Templates are Liquid (render.md, Q391). A template file's name is relative to the pipeline's file, and every file
/// a name can reach, with the partials each renders, is read and parsed when the pipeline loads (Q393, Q405); its
/// media type comes from its name, as <c>report.html.liquid</c> makes <c>text/html</c>, unless <c>type=</c> says
/// (Q397). A template reads the message as <c>msg</c>, its ancestors as <c>fam</c>, and the pipeline's constants; a
/// member the message doesn't have renders as nothing (Q394–Q396).
/// </para>
/// <para>
/// Values written into the output are escaped for its media type (Q398): HTML and XML escape their markup, JSON
/// escapes as JSON, Markdown puts a backslash before its marks, and all text loses its control characters but new
/// lines and tabs. <c>escape=none</c> turns that off: then a value from a message, such as a headline from a feed, can
/// put markup into a page, or commands into what goes to a printer or a terminal. Liquid's <c>raw</c> filter does the
/// same for one value (Q399).
/// </para>
/// <para>
/// Rendering needs no permission (Q403). It may take as long as <c>timeout=</c> or the pipeline's
/// <c>script-timeout</c>, and make up to <c>max-size=</c> characters, 1 MiB unless set (Q402); a template that fails,
/// or goes over either, makes an error, which follows the error policy.
/// </para>
/// </remarks>
[Verb("Render")]
[Emits(typeof(Rendered))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Render(RenderParameters parameters) : AInflection<Message>
{
    private readonly TemplateOutput _output = new()
    {
        MediaType = parameters.Type,
        Escape = parameters.Escape == TemplateEscape.Auto,
        MaxSize = parameters.MaxSize,
    };

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        Rendered rendered;
        try
        {
            rendered = await parameters.Template.RenderAsync(message, _output, cancellationToken).ConfigureAwait(false);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        context.Emit(rendered);
    }
}

/// <summary>Parameters for <see cref="Render"/>.</summary>
public sealed record RenderParameters
{
    /// <summary>The template: a file's name, or one written on the line as <c>liquid'…'</c> or <c>meep'…'</c>, or under it as <c>template = liquid:</c>.</summary>
    [Positional]
    public required Template Template { get; init; }

    /// <summary>The media type to make, such as <c>text/html</c>, rather than the one the template's file name gives.</summary>
    public string? Type { get; init; }

    /// <summary>Whether values are escaped for the media type: <c>auto</c> unless set; <c>none</c> leaves them as they are.</summary>
    public TemplateEscape Escape { get; init; } = TemplateEscape.Auto;

    /// <summary>The most a rendering may make, in characters. 1 MiB unless set.</summary>
    public int MaxSize
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSize), "The size limit must be at least 1 character.");
    } = TemplateOutput.DefaultMaxSize;
}

/// <summary>Whether <see cref="Render"/> escapes the values a template writes.</summary>
public enum TemplateEscape
{
    /// <summary>For the output's media type: HTML, XML, JSON, Markdown or plain text.</summary>
    Auto,

    /// <summary>Not at all: values go into the output as they are.</summary>
    None,
}

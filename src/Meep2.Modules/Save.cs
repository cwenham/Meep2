using System.Security.Cryptography;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Saves each message's text to a file, adding a line to the end by default. A passthrough module: messages carry on
/// downstream straight away. In Meeplang: <c>Save "~/bus/{msg.Created:yyyy-MM-dd}.jsonl"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Folders are created as needed. A leading <c>~</c> means your home folder. What a <c>{msg…}</c> hole gives can't
/// make the path absolute, start it with <c>~</c> or climb out with <c>..</c>, unless <c>any-path=true</c>; and
/// <c>root=</c> keeps every path inside a folder. Each message must hold <c>meep.files.write</c> for the file, as a
/// pipeline's messages do unless it starts with less; one that doesn't is refused with a <c>PermissionDenied</c>, and
/// still carries on downstream, as every message through a passthrough does.
/// </para>
/// <para>
/// With <c>mode=overwrite</c>, a file is replaced whole: whoever reads it finds all of the old text or all of the new,
/// even if Meep is killed part-way. It keeps its owner and permissions, and a symbolic link to it stays (whole-files.md).
/// </para>
/// <para>
/// A file or folder made for a message that's compromising or above can be read only by you. A classified message is
/// refused, unless the line says <c>@clear=classified</c>, and a grave one always is (sensitivity.md, Q848).
/// </para>
/// </remarks>
[Verb("Save")]
[ChecksPermission(MeepPermissions.FilesWrite, "each file it writes")]
[Role(VerbRole.Outlet)]
public sealed class Save(SaveParameters parameters) : APassthrough<Message>, IDryTarget, IHasExit<SaveParameters>
{
    private readonly MessageFiles _files = new(pathsQuoteMessages: parameters.Path.ReadsMessage, parameters.WaitForDisk);

    /// <summary>This machine's disk: the message's text goes there.</summary>
    public static Exit ExitWith(SaveParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return Exit.Disk(FilePlace.Of(parameters.Path, parameters.Root), parameters.Path.ReadsMessage ? "" : parameters.Path.WrittenStart, writtenInFull: true);
    }

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        MessagePath file;
        try
        {
            file = FileFor(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        catch (PathRefusedException exception)
        {
            context.EmitError($"Save refused a path: {exception.Message}", exception);
            return;
        }

        file.DemandWrite(message, context);
        var path = file.Path;
        try
        {
            if (Text(message) is not { } text)
            {
                context.EmitError($"Save format=pem writes certificates, and a {message.GetType().Name} isn't one.");
                return;
            }
            var append = parameters.Mode == SaveMode.Append;
            await _files.WriteAsync(path, append ? text + "\n" : text, append, message, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            context.EmitError($"Couldn't save to {path}: {exception.Message}", exception, SafeText.Of(exception));
        }
    }

    /// <summary>The file it would have written, with <c>root=</c> and <c>~</c> applied, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        MessagePath.Dry(() => FileFor(message), file => file.DemandWrite(message, context));

    // What to write: the message's text, or with format=pem its certificate as PEM, so appending builds a bundle.
    private string? Text(Message message) => parameters.Format switch
    {
        SaveFormat.Pem => message switch
        {
            Certificate certificate => PemEncoding.WriteString("CERTIFICATE", certificate.Der.Span),
            Books.RootCertificate root => root.ToPem(),
            Books.CaCertificate intermediate => intermediate.ToPem(),
            _ => null,
        },
        _ => message.ToText(),
    };

    private MessagePath FileFor(Message message) => MessagePath.For(parameters.Path, message, parameters.Root, parameters.AnyPath);
}

/// <summary>Parameters for <see cref="Save"/>.</summary>
public sealed record SaveParameters
{
    /// <summary>The file to save to, worked out for each message.</summary>
    [Positional]
    [FilePath(RelativeTo = nameof(Root))]
    public required Computed<string> Path { get; init; }

    /// <summary>Whether to add a line to the end of the file or replace it whole. <see cref="SaveMode.Append"/> unless set.</summary>
    public SaveMode Mode { get; init; } = SaveMode.Append;

    /// <summary>
    /// Waits until the disk has what's saved before taking the next message, so a power cut can't lose it or, with
    /// <c>mode=overwrite</c>, leave the file cut short. Off unless set, since it makes each save take milliseconds, and far
    /// longer on a slow SD card, which it also wears sooner.
    /// </summary>
    public bool WaitForDisk { get; init; }

    /// <summary>
    /// A folder every path has to stay inside: relative paths start from it, and a path that leads anywhere else
    /// becomes an error. Paths start from the current folder, and can be anywhere, unless set.
    /// </summary>
    [FilePath]
    public string? Root { get; init; }

    /// <summary>
    /// Lets a message choose any path, through a <c>{msg…}</c> hole: an absolute one, one starting with <c>~</c>, or
    /// one climbing out with <c>..</c>. Off unless set, so a message can only name a file where the pipeline put it.
    /// </summary>
    public bool AnyPath { get; init; }

    /// <summary>
    /// What to write: <c>text</c>, the message's text, unless set; or <c>pem</c>, a certificate as PEM, as for a bundle of
    /// roots for a microcontroller: <c>Save "roots.pem" format=pem</c> under <c>Enumerate "Root Certificates" all=true</c>.
    /// </summary>
    public SaveFormat Format { get; init; }
}

/// <summary>What <see cref="Save"/> writes.</summary>
public enum SaveFormat
{
    /// <summary>The message's text.</summary>
    Text,

    /// <summary>A certificate (a <see cref="Certificate"/> or a <see cref="Books.RootCertificate"/>) as PEM.</summary>
    Pem,
}

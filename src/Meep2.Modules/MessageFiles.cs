using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Keeps the files a module writes messages to from being read by others, once a message is compromising or above
/// (sensitivity.md, Q848): a file or folder it makes for one is yours alone. A file that's there already keeps its
/// permissions, since changing them could break whatever else reads it, and the pipeline is told, once for each.
/// </summary>
/// <param name="pathsQuoteMessages">Whether a message may choose the path, so a notice that names it may quote one.</param>
/// <param name="waitForDisk">Whether what's written has to be on the disk before it's done, folders it makes included.</param>
internal sealed class MessageFiles(bool pathsQuoteMessages, bool waitForDisk = false)
{
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);

    /// <summary>Whether a file made for <paramref name="message"/> must be readable only by the person running Meep.</summary>
    public static bool KeptPrivate(Message message) => message.Sensitivity >= Sensitivity.Compromising;

    /// <summary>The same, for a file at <paramref name="path"/>, which is also kept private if it's marked compromising or above.</summary>
    public static bool KeptPrivate(Message message, string path, ModuleContext context) =>
        KeptPrivate(message) || context.SensitivityOf(path) >= Sensitivity.Compromising;

    /// <summary>Makes the folder a file goes in, if it isn't there.</summary>
    /// <param name="path">The file.</param>
    /// <param name="keptPrivate">Whether a folder it makes is for the person running Meep alone.</param>
    public static void MakeFolder(string path, bool keptPrivate)
    {
        if (Path.GetDirectoryName(path) is not { Length: > 0 } folder)
            return;
        if (keptPrivate)
            PrivateFolders.CreateMissing(folder);
        else
            Directory.CreateDirectory(folder);
    }

    /// <summary>
    /// Writes text to a file for <paramref name="message"/>, making the file and its folder if they aren't there. A file
    /// it doesn't add to is replaced whole (<see cref="WholeFile"/>), so being stopped part-way leaves it as it was.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="text">What to write.</param>
    /// <param name="append">Whether to add it to the end, rather than replace what's there.</param>
    /// <param name="message">The message it's written for.</param>
    /// <param name="context">The module's context, to tell the pipeline through.</param>
    /// <param name="cancellationToken">Gives up.</param>
    public async Task WriteAsync(string path, string text, bool append, Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var keptPrivate = KeptPrivate(message, path, context);
        var made = waitForDisk ? MissingFolders(path) : [];
        MakeFolder(path, keptPrivate);
        foreach (var folder in made)
            WholeFile.SyncFolderOf(folder);
        if (keptPrivate)
            Check(path, context);
        if (!append)
        {
            await WholeFile.WriteAsync(path, keptPrivate ? WholeFileReaders.YouAloneIfNew : WholeFileReaders.AsUsual, WriteText, waitForDisk, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!keptPrivate && !waitForDisk)
        {
            await File.AppendAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
            return;
        }

        var isNew = !File.Exists(path);
        var options = keptPrivate ? PrivateFolders.NewFile(FileMode.Append) : new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write };
        options.Options = FileOptions.Asynchronous;
        var stream = new FileStream(path, options);
        await using (stream.ConfigureAwait(false))
        {
            await WriteText(stream, cancellationToken).ConfigureAwait(false);
            if (waitForDisk)
                await stream.FlushToDiskAsync(cancellationToken).ConfigureAwait(false);
        }
        if (waitForDisk && isNew)
            WholeFile.SyncFolderOf(path);

        async Task WriteText(Stream stream, CancellationToken cancellationToken)
        {
            var writer = new StreamWriter(stream, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
                await writer.WriteAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }

    // The folders above a file that aren't there yet, the highest first.
    private static List<string> MissingFolders(string path)
    {
        var missing = new List<string>();
        for (var folder = Path.GetDirectoryName(path); folder is { Length: > 0 } && !Directory.Exists(folder); folder = Path.GetDirectoryName(folder))
            missing.Insert(0, folder);
        return missing;
    }

    /// <summary>Tells the pipeline, the first time, if others can read a file that's there already and is about to get a compromising message or worse.</summary>
    public void Check(string path, ModuleContext context)
    {
        if (File.Exists(path) && PrivateFolders.OthersCanRead(path) && _told.Add(path))
            context.Notice($"writes compromising messages to {path}, which others on this machine can read. If they shouldn't, take that away with chmod go-r.", quotesMessages: pathsQuoteMessages);
    }
}

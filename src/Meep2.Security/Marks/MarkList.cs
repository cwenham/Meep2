using System.Diagnostics;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.Shared;

namespace Meep2.Security;

/// <summary>
/// The list of marks that holds for every pipeline (sensitivity.md, Q937), kept in Meep's folder as <c>marks</c>, one to a
/// line, as <c>database shop compromising</c>. <c>meep mark</c> changes it, and no pipeline can read or write it, as with
/// everything there.
/// </summary>
/// <param name="meepFolder">Meep's folder.</param>
public sealed class MarkList(string meepFolder)
{
    private const string Header = """
        # How sensitive databases and files are, for every pipeline Meep runs from this folder.
        # Change it with meep mark. Each line is database <name or path> <level>, or files <pattern> <level>.
        """;

    private static readonly TimeSpan s_lockWait = TimeSpan.FromSeconds(10);

    /// <summary>The list's file.</summary>
    public string Path { get; } = System.IO.Path.Combine(meepFolder, "marks");

    /// <summary>The marks in the list, or none if there's no file.</summary>
    /// <exception cref="MarkListException">It can't be read, or a line of it isn't a mark: the message says which.</exception>
    public Marks Load()
    {
        try
        {
            return File.Exists(Path) ? Read(File.ReadAllText(Path)) : Marks.None;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MarkListException($"The list of what's marked sensitive, {Path}, can't be read: {exception.Message}", exception);
        }
    }

    /// <summary>The marks in the list's text.</summary>
    /// <exception cref="MarkListException">A line of it isn't a mark.</exception>
    internal Marks Read(string text)
    {
        var marks = new List<PlaceMark>();
        var number = 0;
        foreach (var line in text.Split('\n'))
        {
            number++;
            if (line.Trim() is not { Length: > 0 } written || written[0] == '#')
                continue;
            try
            {
                marks.Add(ReadLine(written));
            }
            catch (FormatException exception)
            {
                throw new MarkListException($"Line {number} of {Path} isn't a mark: {exception.Message} Each line is database <name or path> <level>, or files <pattern> <level>.", exception);
            }
        }
        return new Marks(marks);
    }

    /// <summary>
    /// Changes the list: reads it, has <paramref name="change"/> say what it should be, and writes that. Other changes wait
    /// for it, so none is lost, and whoever reads it meanwhile finds it as it was.
    /// </summary>
    /// <param name="change">Given the marks as they are, the marks as they should be, or the same ones to leave it alone.</param>
    /// <returns>The marks as they are now.</returns>
    /// <exception cref="MarkListException">The list can't be read.</exception>
    /// <exception cref="IOException">It can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It can't be written.</exception>
    public Marks Change(Func<Marks, Marks> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        PrivateFolders.Create(meepFolder);
        using (Lock())
        {
            var before = Load();
            var after = change(before);
            if (!ReferenceEquals(before, after))
                Write(after);
            return after;
        }
    }

    // A mark as the list has it: what it's on may have spaces in it.
    private PlaceMark ReadLine(string line)
    {
        var words = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var last = words.Length == 2 ? words[1].LastIndexOfAny([' ', '\t']) : -1;
        if (last < 0)
            throw new FormatException("it doesn't say what's marked, and as what.");
        var (named, name) = (words[1][..last].Trim(), words[1][(last + 1)..]);
        if (!SensitivityLevels.TryRead(name, out var level))
            throw new FormatException($"{name} isn't a level of sensitivity.");
        return words[0].ToLowerInvariant() switch
        {
            "database" => PlaceMark.Database(named, level, meepFolder, meepFolder),
            "files" => PlaceMark.Files(named, level, meepFolder),
            _ => throw new FormatException($"it starts with {words[0]}."),
        };
    }

    // Written whole, for the person running Meep alone, and renamed into place, so nothing ever reads half of it.
    private void Write(Marks marks)
    {
        var text = new StringBuilder(Header).Append('\n');
        foreach (var mark in marks.All)
            text.Append(mark).Append('\n');
        var next = Path + ".new";
        using (var stream = new FileStream(next, PrivateFolders.NewFile(FileMode.Create)))
        {
            stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
            stream.Flush(flushToDisk: true);
        }
        File.Move(next, Path, overwrite: true);
    }

    // Held while the list is changed, by this process or another: an advisory lock that only meep mark takes.
    private FileStream Lock()
    {
        var options = PrivateFolders.NewFile(FileMode.OpenOrCreate);
        options.Share = FileShare.None;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(Path + ".lock", options);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < s_lockWait)
            {
                Thread.Sleep(Random.Shared.Next(5, 25));
            }
        }
    }
}

/// <summary>The list of marks can't be read, or a line of it isn't one.</summary>
public sealed class MarkListException : Exception
{
    /// <summary>With no more said.</summary>
    public MarkListException()
    {
    }

    /// <summary>Saying what's wrong.</summary>
    public MarkListException(string message)
        : base(message)
    {
    }

    /// <summary>Saying what's wrong, and what found it.</summary>
    public MarkListException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

using System.Net;
using System.Text;
using Meep2.Shared;

namespace Meep2.Plugins;

/// <summary>
/// The NuGet feeds <c>#plugin nuget:</c> lines install from, kept in Meep's folder as <c>nuget-feeds</c>, one to a
/// line, in the order they're searched (Q620). Without the file, nuget.org alone.
/// </summary>
/// <remarks>
/// A feed is an <c>https://</c> address of a v3 feed, an <c>http://</c> one on this machine, or the full path of a
/// folder of packages (Q622). Lines starting with <c>#</c> are comments.
/// </remarks>
public sealed class NuGetFeeds
{
    /// <summary>nuget.org's v3 feed.</summary>
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";

    /// <summary>The environment variable whose feeds, separated by <c>;</c>, are used in place of the file's (Q620).</summary>
    public const string Variable = "MEEP_NUGET_FEEDS";

    private const string Header = """
        # The NuGet feeds #plugin nuget: lines install from, in the order they're searched.
        # Change it with meep feeds add and meep feeds remove.
        """;

    private readonly List<string> _feeds;

    private NuGetFeeds(string path, List<string> feeds)
    {
        Path = path;
        _feeds = feeds;
    }

    /// <summary>The file's path.</summary>
    public string Path { get; }

    /// <summary>The feeds, in the order they're searched.</summary>
    public IReadOnlyList<string> Feeds => _feeds;

    /// <summary>Reads the list, or starts with nuget.org alone if there's no file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="lenient">Keeps lines that aren't feeds rather than refusing them, so they can be removed.</param>
    /// <exception cref="PluginException">A line isn't a feed Meep can use.</exception>
    public static NuGetFeeds Load(string path, bool lenient = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
            return new NuGetFeeds(path, [NuGetOrg]);
        var feeds = new List<string>();
        var number = 0;
        foreach (var line in File.ReadLines(path))
        {
            number++;
            if (line.Trim() is { Length: 0 } or ['#', ..])
                continue;
            if (!lenient && WhyNot(line.Trim()) is { } problem)
                throw new PluginException($"Line {number} of {path} isn't a feed Meep can use: {problem} Fix it with meep feeds remove, or by editing the file.");
            if (!feeds.Contains(line.Trim(), StringComparer.Ordinal))
                feeds.Add(line.Trim());
        }
        return new NuGetFeeds(path, feeds);
    }

    /// <summary>
    /// The feeds in <see cref="Variable"/>'s value, separated by <c>;</c>, in order, each as
    /// <see cref="Normalise"/> makes it, with a relative folder found from <paramref name="from"/>.
    /// </summary>
    /// <exception cref="PluginException">One isn't a feed Meep can use.</exception>
    public static IReadOnlyList<string> FromVariable(string value, string from)
    {
        ArgumentNullException.ThrowIfNull(value);
        var feeds = new List<string>();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string feed;
            try
            {
                feed = Normalise(part, from);
            }
            catch (FormatException exception)
            {
                throw new PluginException($"{Variable} has {part}, which isn't a feed Meep can use: {exception.Message}");
            }
            if (!feeds.Contains(feed, StringComparer.Ordinal))
                feeds.Add(feed);
        }
        return feeds;
    }

    /// <summary>
    /// A feed as it's written to the file: <c>nuget.org</c> as its address, and a folder as its full path, with
    /// <c>~</c> expanded and a relative path made full from <paramref name="from"/>. Throws if it can't be a feed.
    /// </summary>
    /// <exception cref="FormatException">It isn't a feed Meep can use.</exception>
    public static string Normalise(string feed, string from)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(from);
        feed = feed.Trim();
        if (feed.Equals("nuget.org", StringComparison.OrdinalIgnoreCase))
            return NuGetOrg;
        if (!feed.Contains("://", StringComparison.Ordinal))
            feed = System.IO.Path.GetFullPath(HomeFolder.Expand(feed), from).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        return WhyNot(feed) is { } problem ? throw new FormatException(problem) : feed;
    }

    /// <summary>Why a feed, as written in the file, can't be used, or null if it can.</summary>
    public static string? WhyNot(string feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (feed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(feed, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return $"{feed} isn't an https:// address or a folder.";
            if (uri.Scheme == "http" && !IsThisMachine(uri))
                return $"{feed} is plain http://, which Meep only uses for a feed on this machine: a dependency could be changed on its way. Use https://.";
            if (uri.UserInfo.Length > 0)
                return $"{feed} has a name or password in it. Meep doesn't use feeds that need signing in yet: sync the feed into a folder, and add the folder.";
            return null;
        }
        return System.IO.Path.IsPathFullyQualified(feed) ? null : $"{feed} isn't a full path. Give the folder's full path, or add it with meep feeds add.";
    }

    /// <summary>
    /// Adds a feed before nuget.org (Q621), or at the end if nuget.org isn't listed. Returns false if it's listed
    /// already.
    /// </summary>
    public bool Add(string feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (_feeds.Contains(feed, StringComparer.Ordinal))
            return false;
        var at = _feeds.IndexOf(NuGetOrg);
        _feeds.Insert(at < 0 || feed == NuGetOrg ? _feeds.Count : at, feed);
        return true;
    }

    /// <summary>Takes a feed out of the list. Returns false if it wasn't listed.</summary>
    public bool Remove(string feed) => _feeds.Remove(feed);

    /// <summary>Writes the file, with a comment saying what it is.</summary>
    public async Task SaveAsync()
    {
        PrivateFolders.Create(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var text = new StringBuilder(Header).Append('\n');
        foreach (var feed in _feeds)
            text.Append(feed).Append('\n');
        await WholeFile.WriteTextAsync(Path, WholeFileReaders.AsUsual, text.ToString()).ConfigureAwait(false);
    }

    private static bool IsThisMachine(Uri uri) =>
        uri.IsLoopback || (IPAddress.TryParse(uri.IdnHost, out var address) && IPAddress.IsLoopback(address));
}

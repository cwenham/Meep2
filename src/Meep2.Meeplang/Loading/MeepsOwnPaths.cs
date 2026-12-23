using System.Text.RegularExpressions;
using Meep2.Meeplang.Parsing;
using Meep2.Shared;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Refuses, when the pipeline loads, a path to a file written in a module's line that's in Meep's own folder, which no
/// pipeline may read or write, whatever it holds, except its <c>trees</c> folder (Q321, Q753). A path worked out for
/// each message is refused here if the folder its fixed start names is in Meep's folder, and otherwise when it's
/// opened, by <see cref="SDK.Modules.ModuleContext.DemandFile"/>.
/// </summary>
internal static partial class MeepsOwnPaths
{
    /// <summary>Reports each module's path, among <paramref name="nodes"/>, that's in <paramref name="meepFolder"/>.</summary>
    public static void Check(IEnumerable<LoadNode> nodes, string meepFolder, Diagnostics diagnostics)
    {
        foreach (var node in nodes)
        {
            foreach (var written in node.Candidates.SelectMany(c => c.Parameters.Paths).DistinctBy(p => p.Span))
            {
                if (Of(written) is { } path && MeepsOwnFolder.WhyOutOfReach(written.From is { } from ? $"{written.Text} in {from}" : written.Text, path, meepFolder) is { } why)
                    diagnostics.Error($"{node.Label} can't use this path: {why}", written.Span);
            }
        }
    }

    /// <summary>
    /// The full path to check for what a line writes: the whole path, or the folder its fixed start names when the
    /// rest is worked out for each message or is a wildcard; or null if it's an address that isn't a file's.
    /// </summary>
    internal static string? Of(WrittenPath written)
    {
        var text = written.Text;
        if (s_scheme.Match(text) is { Success: true } scheme)
        {
            if (!scheme.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase))
                return null;
            text = Uri.TryCreate(text, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.AbsolutePath) : text[scheme.Length..];
        }
        var wildcard = text.IndexOfAny(['*', '?']);
        if (wildcard >= 0)
            text = text[..wildcard];
        if (!written.Whole || wildcard >= 0)
        {
            var slash = text.LastIndexOfAny(['/', Path.DirectorySeparatorChar]);
            text = slash < 0 ? "" : text[..(slash + 1)];
        }
        var from = written.From is { } folder ? Path.GetFullPath(HomeFolder.Expand(folder)) : Directory.GetCurrentDirectory();
        try
        {
            return RealPaths.Of(Path.GetFullPath(HomeFolder.Expand(text), from));
        }
        catch (ArgumentException)
        {
            return null; // not a path; the module says so when it runs
        }
    }

    // An address's scheme, as file:// or https://, but not a Windows drive's letter.
    [GeneratedRegex("^([A-Za-z][A-Za-z0-9+.-]+)://")]
    private static partial Regex Scheme();

    private static readonly Regex s_scheme = Scheme();
}

using System.Text;

namespace Meep2.Shared;

/// <summary>
/// Meep's own folder, <c>~/.meep</c> or <c>MEEP_HOME</c>, which no pipeline may read or write, whatever it holds,
/// except its <c>trees</c> folder (Q321, Q753). Its trust store, plugins, vault, state, and the daemon's settings and
/// tokens change only through <c>meep trust</c>, <c>Authorise</c>, <c>Revoke</c> and Meep itself. The runtime asks it
/// for every <c>meep.files.*</c> check, and the loader for every path written in full in a pipeline.
/// </summary>
/// <remarks>
/// A path is compared by its real form (<see cref="RealPaths"/>), so <c>~</c>, <c>..</c> and symbolic links are
/// followed first. It's compared ignoring case and Unicode normalisation, since the disks of a Mac and of Windows ignore
/// both: on a fresh machine, before <c>~/.meep</c> exists, a file saved to <c>~/.MEEP/trust/roots</c> would otherwise
/// become a trust anchor once <c>meep trust init</c> made the folder. The <c>trees</c> folder is matched exactly, so a
/// path written in another case is refused rather than let through.
/// </remarks>
public static class MeepsOwnFolder
{
    /// <summary>The folder in Meep's own folder that pipelines may use: where Learn keeps its trees (Q314).</summary>
    public const string Trees = "trees";

    /// <summary>The trust store's folder in Meep's own folder.</summary>
    public const string Trust = "trust";

    // On every system, so a case-sensitive disk is refused a little more than it needs rather than a Mac too little.
    private static readonly StringComparison s_folderCase = StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Why <paramref name="path"/> is out of a pipeline's reach, or null if it isn't: it's in
    /// <paramref name="meepFolder"/>, other than its <c>trees</c> folder.
    /// </summary>
    /// <param name="path">The file or folder, as the pipeline named it, for the answer to show.</param>
    /// <param name="meepFolder">Meep's own folder.</param>
    public static string? WhyOutOfReach(string path, string meepFolder)
    {
        ArgumentNullException.ThrowIfNull(path);
        return WhyOutOfReach(path, RealPaths.Of(path), meepFolder);
    }

    /// <summary>
    /// Why the file whose real form is <paramref name="realPath"/> is out of a pipeline's reach, or null if it isn't,
    /// as <see cref="WhyOutOfReach(string, string)"/>, for a caller that has the real form already.
    /// </summary>
    /// <param name="path">The file or folder, as the pipeline named it, for the answer to show.</param>
    /// <param name="realPath">Its real form, from <see cref="RealPaths"/>.</param>
    /// <param name="meepFolder">Meep's own folder.</param>
    public static string? WhyOutOfReach(string path, string realPath, string meepFolder)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(realPath);
        ArgumentNullException.ThrowIfNull(meepFolder);
        var meep = RealFolder(meepFolder);
        var real = Normal(realPath).TrimEnd('/', Path.DirectorySeparatorChar);
        if (!Within(real, meep, s_folderCase))
            return null;
        if (Within(real, meep + Path.DirectorySeparatorChar + Trees, StringComparison.Ordinal) && !real.Equals(meep + Path.DirectorySeparatorChar + Trees, StringComparison.Ordinal))
            return null;
        var trust = meep + Path.DirectorySeparatorChar + Trust;
        return Within(real, trust, s_folderCase)
            ? $"{path} is in the trust store, {trust}, which no pipeline may read or write, whatever it holds. It changes only through meep trust, Authorise and Revoke."
            : $"{path} is in Meep's own folder, {meep}, which no pipeline may read or write, whatever it holds, except its trees folder. Its trust store changes only through meep trust, Authorise and Revoke.";
    }

    // Whether a path is a folder or inside it.
    private static bool Within(string path, string folder, StringComparison comparison) =>
        path.Equals(folder, comparison)
        || (path.Length > folder.Length && path.StartsWith(folder, comparison) && path[folder.Length] is '/' or '\\');

    private static string Normal(string path) => path.IsNormalized(NormalizationForm.FormC) ? path : path.Normalize(NormalizationForm.FormC);

    // Meep's folder's real form, worked out at most once a second, as a scope's is. A class, so threads swap it whole.
    private sealed record Known(string Folder, string Real, long Until);

    private static Known? s_known;

    private static string RealFolder(string folder)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (s_known is { } known && known.Folder == folder && now < known.Until)
            return known.Real;
        var real = Normal(RealPaths.Of(folder)).TrimEnd('/', Path.DirectorySeparatorChar);
        s_known = new Known(folder, real, now + System.Diagnostics.Stopwatch.Frequency);
        return real;
    }
}

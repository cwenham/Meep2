using System.Reflection;

namespace Meep2.Shared;

/// <summary>
/// Which build of Meep a program is, as its assembly says: its version, and the commit it was built from, so a client
/// can tell two hosts running the same build from two that aren't, and find the source a host runs.
/// </summary>
/// <param name="Version">The version, such as <c>2.0.64</c>. Builds from two branches can share one.</param>
/// <param name="Commit">The commit it was built from, in full, or null for a build made without git.</param>
/// <param name="Uncommitted">
/// Whether what it was built from had changes that weren't in <paramref name="Commit"/>, or null without a commit.
/// </param>
public sealed record MeepBuild(string Version, string? Commit, bool? Uncommitted)
{
    // What Directory.Build.props puts after the commit when there were changes that weren't committed.
    private const string UncommittedMark = "uncommitted";

    /// <summary>The build an assembly is from.</summary>
    public static MeepBuild Of(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return Read(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "?");
    }

    /// <summary>
    /// Reads a build from an informational version: <c>2.0.64</c>, <c>2.0.64+</c> and the commit, or that and
    /// <c>.uncommitted</c>.
    /// </summary>
    public static MeepBuild Read(string informationalVersion)
    {
        ArgumentNullException.ThrowIfNull(informationalVersion);
        var plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0)
            return new MeepBuild(informationalVersion, null, null);
        var version = informationalVersion[..plus];
        var about = informationalVersion[(plus + 1)..].Split('.');
        return about[0].Length > 0 && about[0].All(char.IsAsciiHexDigit)
            ? new MeepBuild(version, about[0], about.Contains(UncommittedMark))
            : new MeepBuild(version, null, null);
    }
}

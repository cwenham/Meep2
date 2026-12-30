namespace Meep2.SDK.Tables;

/// <summary>
/// The names databases in Meep's folder are given by (sql.md, Q760): as in <c>database="shop"</c>, or under
/// <c>defaults</c> (Q777). A name is a file's in <c>~/.meep/databases</c>, so it can't make a path.
/// </summary>
public static class DatabaseNames
{
    private static readonly char[] s_notInNames = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// <paramref name="name"/>, if a database can be called it: letters, digits, spaces and most punctuation, at most
    /// 100 characters, but no slashes, colons, quotes or wildcards, and not starting with a dot.
    /// </summary>
    /// <exception cref="ArgumentException">It can't, saying why.</exception>
    public static string Check(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A database needs a name.", nameof(name));
        if (name.IndexOfAny(s_notInNames) >= 0 || name.StartsWith('.') || name.Any(char.IsControl) || name.Length > 100)
            throw new ArgumentException($"\"{name}\" can't be a database's name, which is a file's name in Meep's folder: no slashes, colons, quotes or wildcards, and not starting with a dot. Use file= for a database somewhere else.", nameof(name));
        return name;
    }

    /// <summary>The file a database in Meep's folder is kept in, by its name.</summary>
    public static string FileOf(string meepFolder, string name)
    {
        ArgumentNullException.ThrowIfNull(meepFolder);
        ArgumentNullException.ThrowIfNull(name);
        return System.IO.Path.Combine(meepFolder, "databases", name + ".sqlite");
    }

    /// <summary>A name a database can be called, made from <paramref name="pipeline"/>'s: what a name can't have becomes <c>_</c>.</summary>
    public static string For(string pipeline)
    {
        var name = new string([.. (string.IsNullOrWhiteSpace(pipeline) ? "pipeline" : pipeline).Select(c => Array.IndexOf(s_notInNames, c) >= 0 || char.IsControl(c) ? '_' : c)]);
        return name.TrimStart('.') is { Length: > 0 } trimmed ? trimmed[..Math.Min(trimmed.Length, 100)] : "pipeline";
    }
}

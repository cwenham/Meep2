namespace Meep2.Meeplang.Syntax;

/// <summary>The languages Meep runs scripts in, and the files they're written in.</summary>
public static class ScriptLanguages
{
    /// <summary>Lua 5.4.</summary>
    public const string Lua = "lua";

    /// <summary>Every language Meep runs scripts in.</summary>
    public static IReadOnlyList<string> All { get; } = [Lua];

    /// <summary>Liquid, a template language (render.md).</summary>
    public const string Liquid = "liquid";

    /// <summary>Meeplang's own holes, as a template written on a line: <c>meep'Hello, {msg.Name}'</c> (Q392).</summary>
    public const string Meep = "meep";

    /// <summary>The template languages, which <c>Render</c> takes, written as scripts are.</summary>
    public static IReadOnlyList<string> Templates { get; } = [Liquid, Meep];

    /// <summary>Whether <paramref name="language"/> is a template language rather than a script's.</summary>
    public static bool IsTemplate(string language) => Templates.Contains(language, StringComparer.Ordinal);

    /// <summary>Why <paramref name="language"/> isn't a language Meep runs scripts in, or null if it is.</summary>
    public static string? WhyNotKnown(string language) =>
        All.Contains(language, StringComparer.Ordinal)
            ? null
            : $"Meep doesn't run scripts in {language}. It runs them in {string.Join(", ", All)}.";

    /// <summary>
    /// Why <paramref name="language"/> isn't a language for a script or a template written under or on a module's
    /// line, or null if it is.
    /// </summary>
    public static string? WhyNotKnownInline(string language) =>
        All.Contains(language, StringComparer.Ordinal) || IsTemplate(language)
            ? null
            : $"Meep doesn't know {language}. It runs scripts in {string.Join(", ", All)}, and renders templates in {string.Join(", ", Templates)}.";

    /// <summary>The language a file of its own is written in, by its extension, or null if it isn't a script's file.</summary>
    public static string? OfFile(string path) =>
        string.Equals(Path.GetExtension(path), ".lua", StringComparison.OrdinalIgnoreCase) ? Lua : null;

    /// <summary>
    /// The library a script file brings in is named after the file, with its first letter in capitals, as
    /// <c>conversions.lua</c> brings in <c>Conversions</c>. Null if the file's name isn't a word Meeplang can use.
    /// </summary>
    public static string? LibraryName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
            return null;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}

/// <summary>
/// A script's text, as it was taken from a Meeplang file (indented under its header, fenced with <c>```</c>, or in a
/// one-line <c>lua'…'</c>) or from a file of its own, and where each of its lines came from.
/// </summary>
public sealed class ScriptBody
{
    private readonly int[] _stripped;

    internal ScriptBody(IReadOnlyList<string> lines, int firstLine, IReadOnlyList<int> stripped, string? file, int firstCovered, int lastCovered)
    {
        Text = string.Join('\n', lines);
        LineCount = lines.Count;
        FirstLine = firstLine;
        _stripped = [.. stripped];
        File = file;
        FirstCovered = firstCovered;
        LastCovered = lastCovered;
    }

    /// <summary>The script, its lines joined with <c>\n</c>, with the indentation Meeplang needed taken off.</summary>
    public string Text { get; }

    /// <summary>How many lines it has.</summary>
    public int LineCount { get; }

    /// <summary>The line of the file its first line is on.</summary>
    public int FirstLine { get; }

    /// <summary>The file it's in, for an included file, or null for the pipeline's own, as spans name them.</summary>
    public string? File { get; }

    /// <summary>The first line of the file it takes up, which is a fence's line for a fenced script.</summary>
    public int FirstCovered { get; }

    /// <summary>The last line of the file it takes up, which is the closing fence's line for a fenced script.</summary>
    public int LastCovered { get; }

    /// <summary>
    /// Where a place in the script is in the file: a line and column of the script, counting from 1, as a script's
    /// engine reports them, and how many columns.
    /// </summary>
    public SourceSpan At(int line, int column = 1, int length = 0)
    {
        var index = Math.Clamp(line, 1, Math.Max(LineCount, 1)) - 1;
        var stripped = index < _stripped.Length ? _stripped[index] : 0;
        return new SourceSpan(FirstLine + index, Math.Max(column, 1) + stripped, length, File);
    }

    /// <summary>The script, for tests and messages.</summary>
    public override string ToString() => Text;
}

/// <summary>
/// A script written as a parameter's value, confined to the module it's under: <c>name = lua:</c> with its lines
/// under it, or <c>lua'…'</c> on one line.
/// </summary>
/// <param name="Language">The language it's in, such as <c>lua</c>.</param>
/// <param name="Body">Its text.</param>
/// <param name="Span">Where it's written on the parameter's line: <c>lua:</c>, or the whole of <c>lua'…'</c>.</param>
public sealed record ScriptSyntax(string Language, ScriptBody Body, SourceSpan Span) : ExpressionSyntax(Span);

/// <summary>A <c>library Name</c> block, which holds named scripts, or a script file an <c>#include</c> brings in.</summary>
/// <param name="Name">Its name, which uses of its scripts put before theirs, as in <c>Conversions.Fahrenheit</c>.</param>
/// <param name="NameSpan">Where the name is written: on the <c>library</c> line, or the <c>#include</c> line for a file.</param>
/// <param name="Path">The file it's in, or the script file itself.</param>
public sealed record LibraryBlock(string Name, SourceSpan NameSpan, string Path);

/// <summary>
/// A named script: <c>script Name lua</c> at the left margin or in a library, with its lines under it, or a script
/// file an <c>#include</c> brings in, whose functions are the scripts.
/// </summary>
public sealed class ScriptBlock
{
    internal ScriptBlock(string? name, SourceSpan nameSpan, string language, SourceSpan languageSpan, LibraryBlock? library, string path)
    {
        Name = name;
        NameSpan = nameSpan;
        Language = language;
        LanguageSpan = languageSpan;
        Library = library;
        Path = path;
    }

    /// <summary>Its name, or null for a script file, whose functions are named by the file's own code.</summary>
    public string? Name { get; }

    /// <summary>Where its name is written, or the <c>#include</c> line for a script file.</summary>
    public SourceSpan NameSpan { get; }

    /// <summary>The language it's in, such as <c>lua</c>.</summary>
    public string Language { get; }

    /// <summary>Where the language is written.</summary>
    public SourceSpan LanguageSpan { get; }

    /// <summary>The library it's in, or null for one at the left margin.</summary>
    public LibraryBlock? Library { get; }

    /// <summary>Whether this is a whole script file, a module whose functions are the scripts (Q346).</summary>
    public bool IsModule => Name is null;

    /// <summary>Its text. Set once its lines have been read.</summary>
    public ScriptBody Body { get; internal set; } = null!;

    /// <summary>Its settings, such as <c>holds="meep.files.read:~/notes/**"</c>.</summary>
    public IReadOnlyList<ArgumentSyntax> Settings { get; internal init; } = [];

    /// <summary>Its modifiers, such as <c>@permission=ReadNotes</c>, which apply wherever it's used.</summary>
    public IReadOnlyList<ModifierSyntax> Modifiers { get; internal init; } = [];

    /// <summary>The file it's written in, or the script file itself.</summary>
    public string Path { get; }

    /// <summary>Its full name: <c>Library.Name</c> in a library, its name alone otherwise, or the library's for a file.</summary>
    public string FullName => Library is null ? Name! : Name is null ? Library.Name : $"{Library.Name}.{Name}";
}

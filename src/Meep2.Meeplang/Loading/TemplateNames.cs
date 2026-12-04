using System.Text;
using System.Text.RegularExpressions;
using Meep2.Meeplang.Syntax;
using Meep2.Scripting.Templates;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// How a template's name on a module's line finds files (render.md, Q393, Q405), for the loader and for editors: a
/// name is relative to the pipeline's file and stays under its folder, and a name with holes, as
/// <c>"mail/{msg.Kind}.html.liquid"</c>, reaches the files its pattern, <c>mail/*.html.liquid</c>, matches, where each
/// hole stands for part of one file or folder name.
/// </summary>
public static class TemplateNames
{
    /// <summary>The most files looked through under a pipeline's folder.</summary>
    public const int MaxFiles = 10_000;

    private static readonly string[] s_skipped = ["bin", "obj", "node_modules"];

    /// <summary>
    /// Every template file under a folder, by name relative to it with <c>/</c> between folders, in order, leaving out
    /// hidden folders and those builds and packages go in.
    /// </summary>
    public static IReadOnlyList<string> Under(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var found = new List<string>();
        if (!Directory.Exists(folder))
            return found;
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        var folders = new Stack<string>([folder]);
        while (folders.Count > 0 && found.Count < MaxFiles)
        {
            var current = folders.Pop();
            foreach (var file in Directory.EnumerateFiles(current, "*" + LiquidLibrary.Extension, options))
                found.Add(Path.GetRelativePath(folder, file).Replace('\\', '/'));
            foreach (var sub in Directory.EnumerateDirectories(current, "*", options))
            {
                var leaf = Path.GetFileName(sub);
                if (!leaf.StartsWith('.') && !s_skipped.Contains(leaf, StringComparer.OrdinalIgnoreCase))
                    folders.Push(sub);
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>The parts of a name as written: text, and holes. Null if the value isn't text.</summary>
    public static IReadOnlyList<TemplatePart>? PartsOf(ExpressionSyntax value) => value switch
    {
        TemplateSyntax template => template.Parts,
        LiteralSyntax { Value: string text } => [new TextPart(text)],
        _ => null,
    };

    /// <summary>A name as people read it, with <c>*</c> for each hole: <c>mail/*.html.liquid</c>.</summary>
    public static string Written(IReadOnlyList<TemplatePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return string.Concat(parts.Select(p => p is TextPart text ? text.Text : "*")).Replace('\\', '/');
    }

    /// <summary>The names under a folder that a name, with holes or without, can reach.</summary>
    public static IReadOnlyList<string> Reachable(IReadOnlyList<TemplatePart> parts, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(names);
        var pattern = Pattern(parts);
        return [.. names.Where(name => pattern.IsMatch(name))];
    }

    /// <summary>The pattern a name matches, with each hole standing for part of one file or folder name.</summary>
    public static Regex Pattern(IReadOnlyList<TemplatePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var pattern = new StringBuilder("^");
        foreach (var part in parts)
            pattern.Append(part is TextPart text ? Regex.Escape(text.Text.Replace('\\', '/')) : "[^/]*");
        return new Regex(pattern.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>The folder a name with holes starts from: its folders before the first hole, as <c>mail</c> for <c>mail/{msg.Kind}.liquid</c>.</summary>
    public static string FixedFolder(IReadOnlyList<TemplatePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var fixedText = string.Concat(parts.TakeWhile(p => p is TextPart).Select(p => ((TextPart)p).Text)).Replace('\\', '/');
        var slash = fixedText.LastIndexOf('/');
        return slash < 0 ? "." : fixedText[..slash];
    }

    /// <summary>Why a template's name can't be used, or null if it can: it must stay under the pipeline's folder.</summary>
    public static string? WhyNot(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var path = name.Replace('\\', '/');
        if (path.Length == 0)
            return "it's empty";
        if (path.StartsWith('~'))
            return "it starts with ~, and a template's name is relative to the pipeline's file";
        if (path.StartsWith('/') || Path.IsPathRooted(name) || path.Contains("://", StringComparison.Ordinal))
            return "it's absolute, and a template's name is relative to the pipeline's file";
        if (path.Split('/').Contains(".."))
            return "it climbs out of the pipeline's folder with ..";
        return null;
    }
}

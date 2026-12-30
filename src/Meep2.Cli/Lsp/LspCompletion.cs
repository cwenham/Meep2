using System.Text.Json.Nodes;
using Meep2.Meeplang.Loading;
using Meep2.SDK.Modules;

namespace Meep2.Cli;

/// <summary><c>textDocument/completion</c>: what fits where the cursor is in an open file.</summary>
/// <param name="workspace">The open files and the verbs each can use.</param>
internal sealed class LspCompletion(LspWorkspace workspace)
{
    private static readonly string[] s_modifiers = ["buffer", "bypass", "errors", "no-errors", "expires", "accept-expired", "on-error", "permission", "proof", "trust", "sensitivity", "lower", "expose", "clear", "state"];
    private static readonly string[] s_defaults = ["buffer", "expires", "on-error", "keep-finished", "reveal", "sensitive-databases", "sensitive-files"];
    private static readonly string[] s_keywords = ["defaults", "const", "choices", "template", "#include", "#plugin", "#permission", "#holds"];

    // What fits where the cursor is: a book in a module's quoted value that takes one, a modifier after @, a message
    // type after is, a choice compared with a member that's an enumeration's, a setting under defaults, or a verb.
    public JsonNode Complete(JsonNode parameters)
    {
        if (workspace.InScript(parameters))
            return new JsonObject { ["isIncomplete"] = false, ["items"] = new JsonArray() }; // Lua's, not Meeplang's
        var (line, word) = LineBefore(parameters);
        var registry = workspace.RegistryFor(parameters);
        if (TemplateName(line, registry) is { } template && template.Start + template.Text.Length == line.Length && workspace.Of(parameters) is { } document)
            return CompleteTemplates(parameters, template.Start, document.Path);
        if (BookValue(line, registry) is { } quote)
            return CompleteBooks(parameters, quote, registry);
        IEnumerable<(string Label, int Kind, string? Detail)> items;
        if (SetNamed(line) is { } named && DeclaredIn(parameters).FirstOrDefault(c => c.Name == named) is { } set)
            items = set.Choices.Where(c => !c.IsQuoted).Select(c => (c.Name, 20, (string?)set.Name));
        else if (ComparedMember(line) is { } member)
            items = Choices(registry, member) is [_, ..] choices ? choices : DeclaredChoices(parameters);
        else if (word.StartsWith('@'))
            items = s_modifiers.Select(m => ("@" + m, 14, (string?)"modifier"));
        else if (line.TrimEnd().EndsWith(" is", StringComparison.Ordinal) || line.EndsWith(" is ", StringComparison.Ordinal) || line.EndsWith(" is not ", StringComparison.Ordinal))
            items = registry.MessageTypeNames.Select(t => (t, 7, (string?)"message type"));
        else if (line.Length > 0 && char.IsWhiteSpace(line[0]) && UnderDefaults(parameters))
            items = s_defaults.Select(d => (d, 10, (string?)"default"));
        else
            items = registry.Verbs.Select(v => (v, 3, (string?)Describe(registry, v))).Concat(s_keywords.Select(k => (k, 14, (string?)"keyword")));
        var list = new JsonArray();
        foreach (var (label, kind, detail) in items.OrderBy(i => i.Label, StringComparer.Ordinal))
            list.Add(new JsonObject { ["label"] = label, ["kind"] = kind, ["detail"] = detail });
        return new JsonObject { ["isIncomplete"] = false, ["items"] = list };
    }

    // The members from the message to one being compared with something not written yet, or only begun, as in
    // msg.Event == del or fam.Files?.Event !=. Null anywhere else.
    private static string[]? ComparedMember(string line) =>
        s_comparedMember.Match(line) is { Success: true } match
            ? match.Groups["path"].Value.Split(['.', '?'], StringSplitOptions.RemoveEmptyEntries)
            : null;

    // Which type the message is may not be known while a line is being written, so it's the choices of every type with
    // such a member, saying whose they are. A member that isn't an enumeration's has none, and so nothing to offer.
    private static IReadOnlyList<(string Label, int Kind, string? Detail)> Choices(ModuleRegistry registry, string[] member) =>
        [.. registry.ChoicesOf(member)
            .SelectMany(found => found.Choices.Select(choice => (Choice: choice, found.Member)))
            .GroupBy(found => found.Choice, found => found.Member, StringComparer.Ordinal)
            .Select(choice => (choice.Key, 20, (string?)string.Join(", ", choice)))];

    // The choices the pipeline declares itself, for a member no message type says is an enumeration's: JSON's, as in
    // msg.stage >= review. Each is written as it has to be, with its set's name if it isn't a plain word or another
    // set has it too.
    private IEnumerable<(string Label, int Kind, string? Detail)> DeclaredChoices(JsonNode parameters) =>
        DeclaredIn(parameters)
            .SelectMany(set => set.Choices.Select(choice => (Set: set.Name, Choice: choice)))
            .GroupBy(found => found.Choice.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(same => same.Select(found => (
                found.Choice.IsQuoted ? $"{found.Set}[\"{found.Choice.Name}\"]" : same.Count() > 1 ? $"{found.Set}.{found.Choice.Name}" : found.Choice.Name,
                20,
                (string?)found.Set)));

    private IEnumerable<Meep2.Meeplang.Syntax.ChoicesSyntax> DeclaredIn(JsonNode parameters) =>
        workspace.SyntaxOf(parameters) is { } syntax ? syntax.Included.SelectMany(i => i.Choices).Concat(syntax.Choices) : [];

    // The name a member is being written after, as Stage in msg.stage >= Stage.re. Null anywhere else.
    private static string? SetNamed(string line) =>
        s_setNamed.Match(line) is { Success: true } match ? match.Groups["set"].Value : null;

    private static readonly System.Text.RegularExpressions.Regex s_setNamed =
        new(@"(?<![\w.?])(?<set>[A-Za-z_]\w*)\.\w*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex s_comparedMember =
        new(@"\b(?:msg|item|fam\??\.\w+)\??\.(?<path>\w+(?:\??\.\w+)*)\s*(?:==|!=|<=?|>=?|\?\?)\s*\w*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Where a book's name starts, when the cursor is in the quoted value straight after a verb whose value is a book,
    // as in Enumerate "Coun (Q168).
    private static int? BookValue(string line, ModuleRegistry registry)
    {
        var match = s_bookValue.Match(line);
        if (!match.Success)
            return null;
        var verb = match.Groups["verb"].Value;
        var dot = verb.IndexOf('.', StringComparison.Ordinal);
        IReadOnlyList<ModuleRegistration>? inflections = null;
        if (!registry.TryGetVerb(verb, out inflections) && dot > 0)
        {
            if (!registry.TryGetVerb(verb[..dot], out inflections) && !registry.TryGetPluginVerb(verb[..dot], verb[(dot + 1)..], out inflections))
                inflections = null;
        }
        var takesBook = inflections?.Any(r => r.ParametersType?.GetProperties()
            .Any(p => p.IsDefined(typeof(PositionalAttribute), false) && p.PropertyType == typeof(Meep2.SDK.Library.Book)) == true) == true;
        return takesBook ? match.Groups["name"].Index : null;
    }

    /// <summary>
    /// The template's name being written on a line, where its verb takes a template, as <c>Render "mail/</c>: where the
    /// name starts and what's written of it, to the end of the line or its closing quote. Null on any other line.
    /// </summary>
    public static (int Start, string Text)? TemplateName(string line, ModuleRegistry registry)
    {
        var match = s_templateValue.Match(line);
        if (!match.Success || !registry.TryGetVerb(match.Groups["verb"].Value, out var inflections))
            return null;
        var takesTemplate = inflections.Any(r => r.ParametersType?.GetProperties()
            .Any(p => p.IsDefined(typeof(PositionalAttribute), false) && p.PropertyType == typeof(Template)) == true);
        return takesTemplate ? (match.Groups["name"].Index, match.Groups["name"].Value) : null;
    }

    /// <summary>A template's name as written, in parts: text, and a hole for each <c>{…}</c>.</summary>
    public static IReadOnlyList<Meep2.Meeplang.Syntax.TemplatePart> PartsOf(string written)
    {
        List<Meep2.Meeplang.Syntax.TemplatePart> parts = [];
        var at = 0;
        foreach (System.Text.RegularExpressions.Match hole in s_hole.Matches(written))
        {
            if (hole.Index > at)
                parts.Add(new Meep2.Meeplang.Syntax.TextPart(written[at..hole.Index]));
            parts.Add(new Meep2.Meeplang.Syntax.HolePart(new Meep2.Meeplang.Syntax.LiteralSyntax(null, default), null));
            at = hole.Index + hole.Length;
        }
        if (at < written.Length)
            parts.Add(new Meep2.Meeplang.Syntax.TextPart(written[at..]));
        return parts;
    }

    // The template files under the pipeline's folder, each replacing what's been typed of the name so far.
    private static JsonObject CompleteTemplates(JsonNode parameters, int start, string path)
    {
        var line = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        var range = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = character },
        };
        var list = new JsonArray();
        foreach (var name in TemplateNames.Under(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "."))
        {
            list.Add(new JsonObject
            {
                ["label"] = name,
                ["kind"] = 17,
                ["detail"] = Meep2.Scripting.Templates.TemplateEscaping.MediaTypeOf(name),
                ["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = name },
            });
        }
        return new JsonObject { ["isIncomplete"] = false, ["items"] = list };
    }

    private static readonly System.Text.RegularExpressions.Regex s_templateValue =
        new(@"^\s*(?:\+\s*)?(?<verb>[A-Za-z_][\w.]*)\s+""(?<name>[^""]*)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex s_hole =
        new(@"\{[^{}]*\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex s_bookValue =
        new(@"^\s*(?<verb>[A-Za-z_][\w.]*)\s+""(?<name>[^""]*)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // The library's books, each replacing what's been typed of the name so far, spaces and all.
    private static JsonObject CompleteBooks(JsonNode parameters, int start, ModuleRegistry registry)
    {
        var line = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        var range = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = character },
        };
        var list = new JsonArray();
        foreach (var book in registry.Books.Order(StringComparer.OrdinalIgnoreCase))
        {
            list.Add(new JsonObject
            {
                ["label"] = book,
                ["kind"] = 18,
                ["detail"] = "book",
                ["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = book },
            });
        }
        return new JsonObject { ["isIncomplete"] = false, ["items"] = list };
    }


    private static string Describe(ModuleRegistry registry, string verb) =>
        registry.TryGetVerb(verb, out var inflections) ? $"{inflections[0].Role.ToString().ToLowerInvariant()}: {string.Join(", ", inflections.Select(i => i.Inflection))}" : "module";

    private (string Line, string Word) LineBefore(JsonNode parameters)
    {
        if (workspace.Of(parameters) is not { } document)
            return ("", "");
        var lines = document.Text.Split('\n');
        var lineNumber = parameters["position"]!["line"]!.GetValue<int>();
        if (lineNumber >= lines.Length)
            return ("", "");
        var line = lines[lineNumber][..Math.Min(parameters["position"]!["character"]!.GetValue<int>(), lines[lineNumber].Length)];
        var space = line.LastIndexOf(' ');
        return (line, line[(space + 1)..]);
    }

    // Whether the line at the cursor is in the defaults block.
    private bool UnderDefaults(JsonNode parameters)
    {
        if (workspace.Of(parameters) is not { } document)
            return false;
        var lines = document.Text.Split('\n');
        for (var i = parameters["position"]!["line"]!.GetValue<int>() - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
                continue;
            return line.Trim() == "defaults";
        }
        return false;
    }

}

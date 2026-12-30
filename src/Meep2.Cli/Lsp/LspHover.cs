using System.Text;
using System.Text.Json.Nodes;
using Meep2.Meeplang.Loading;
using Meep2.Shared;

namespace Meep2.Cli;

/// <summary><c>textDocument/hover</c>: a verb's inflections and their parameters, for the word under the cursor.</summary>
/// <param name="workspace">The open files and the verbs each can use.</param>
internal sealed class LspHover(LspWorkspace workspace)
{
    public JsonNode? Hover(JsonNode parameters)
    {
        if (workspace.Of(parameters) is not { } document || workspace.InScript(parameters))
            return null;
        var lineNumber = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        if (Templates(document, lineNumber, character, workspace.RegistryFor(parameters)) is { } templates)
            return Markdown(templates);
        var word = WordAt(document.Text, lineNumber, character, out var at);
        if (word is "permission" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(Gate(document.Text.Split('\n')[lineNumber], workspace.RegistryFor(parameters)));
        if (word is "proof" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(Proof);
        if (word is "holds" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '#')
            return Markdown(Holds);
        if (word is "trust" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(ModuleTrust);
        if (word is "sensitivity" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(ModuleSensitivity);
        if (word is "lower" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(ModuleLower);
        if (word is "expose" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(ModuleExpose);
        if (word is "clear" && at > 0 && document.Text.Split('\n')[lineNumber][at - 1] == '@')
            return Markdown(ModuleClear);
        var notes = NotesAt(document, lineNumber);
        if (word is null || !workspace.RegistryFor(parameters).TryGetVerb(word, out var inflections))
            return notes.Count > 0 ? Markdown(string.Join("\n\n", notes)) : null;
        var markdown = new StringBuilder($"**{word}** ({inflections[0].Role.ToString().ToLowerInvariant()})");
        foreach (var note in notes)
            markdown.Append("\n\n").Append(note);
        if (inflections[0].AliasOf is { } aliasOf)
            markdown.Append($", another name for **{aliasOf}**");
        foreach (var inflection in VerbCatalogue.Describe(inflections))
        {
            markdown.Append($"\n\n`{word}.{inflection.Inflection}`");
            if (inflection.Description is { } description)
                markdown.Append(": ").Append(description);
            if (inflection.Requires.Count > 0)
                markdown.Append($"\n\nAlways needs {string.Join(" and ", inflection.Requires.Select(p => $"`{p}`"))}, which a pipeline can't remove.");
            if (inflection.Checks.Count > 0)
                markdown.Append($"\n\nChecks {string.Join("; ", inflection.Checks)}.");
            if (inflection.Untrusted)
                markdown.Append("\n\nBrings in text from outside: what it makes can trigger what the pipeline names in full, but can't choose a file, a host or a script's call, or pass a gate, unless `@trust` lists what to trust it with.");
            if (inflection.FollowsInstructions)
                markdown.Append("\n\nFollows instructions in the text it's given, so whoever wrote the text has a say in what it makes.");
            foreach (var parameter in inflection.Parameters)
                AppendParameter(markdown, parameter);
        }
        return Markdown(markdown.ToString());
    }

    // What the parameters of the module written on this line say they mean, as Interval's next times (Q745), and how
    // sensitive the messages at it can be, if anything says they're more than usual (Q858).
    private static IReadOnlyList<string> NotesAt(LspDocument document, int lineNumber)
    {
        if (document.Shape is not { } shape)
            return [];
        var line = lineNumber + 1;
        var module = shape.Modules.FirstOrDefault(m =>
            m.Syntax.Written.Extent is var extent && extent.File is null && extent.StartLine <= line && line <= extent.EndLine && m.CopyOf is null);
        if (module is null)
            return [];
        var notes = module.Notes(shape.Describing(TimeProvider.System));
        return module.Levels.AreMarked ? [.. notes, module.Levels.ToString()] : notes;
    }

    // On a template's name with holes, as Render "mail/{msg.Kind}.html.liquid", the templates it can reach (Q405).
    private static string? Templates(LspDocument document, int lineNumber, int character, ModuleRegistry registry)
    {
        var lines = document.Text.Split('\n');
        if (lineNumber >= lines.Length || LspCompletion.TemplateName(lines[lineNumber].TrimEnd('\r'), registry) is not { } name)
            return null;
        if (character < name.Start || character > name.Start + name.Text.Length || !name.Text.Contains('{', StringComparison.Ordinal))
            return null;
        var parts = LspCompletion.PartsOf(name.Text);
        var folder = Path.GetDirectoryName(Path.GetFullPath(document.Path)) ?? ".";
        var reachable = TemplateNames.Reachable(parts, TemplateNames.Under(folder));
        var written = TemplateNames.Written(parts);
        return reachable.Count == 0
            ? $"`{written}` matches no template under {folder}."
            : $"`{written}` can render:\n\n{string.Join("\n", reachable.Select(t => $"- `{t}`"))}";
    }

    private static JsonObject Markdown(string text) =>
        new() { ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = text } };

    private const string ModuleSensitivity =
        "**@sensitivity** (modifier): how bad it would be if what the module makes got out, as in `@sensitivity=compromising`. " +
        "What's made from its messages is at least as sensitive. From `delicate` up, the text of errors about them is left out " +
        "of the log and traces, as it may quote them.\n\n" +
        "- `benign`: nothing sensitive at all, such as a bus timetable\n" +
        "- `delicate`: low-threat details, such as names and email addresses\n" +
        "- `compromising`: high-threat details, such as API keys, passwords and chat logs\n" +
        "- `classified`: for your eyes only, such as medical histories\n" +
        "- `grave`: could endanger a life. For extreme cases only.\n\n" +
        "Without it, they're `unmarked`: nobody has said. `Mark` raises the level of messages part-way down.";

    private const string ModuleLower =
        "**@lower** (modifier): what the module makes is no more sensitive than this, whatever it's made from, as in " +
        "`Render \"counts.md.liquid\" @lower=benign`. It's you saying so: check that nothing sensitive is left in it. " +
        "The module's errors keep their level, as they may quote what it was given.\n\n" +
        "It needs `meep.sensitivity.lower`, for the level it lowers from. Nothing lowers a grave message. Below it, " +
        "`fam` can't read what's more sensitive than the message, unless the line names what's fit to use with `@expose`.";

    private const string ModuleExpose =
        "**@expose** (modifier): the members of more sensitive ancestors that are fit to use on this line, below an " +
        "`@lower`, as in `@expose=\"fam.Transcript.project fam.Transcript.file\"`. Each exposes everything inside it. " +
        "It needs `meep.sensitivity.lower`, for the ancestor's level, and nothing exposes a grave one.";

    private const string ModuleClear =
        "**@clear** (modifier): the most sensitive message that may leave the pipeline here, as in " +
        "`Send \"https://example.com/in\" @clear=compromising`. It's exact: `@clear=benign` lets nothing out but what's marked " +
        "benign. The message isn't changed. One that's more sensitive isn't let out, and gives a `NotCleared` error.\n\n" +
        "Without it, `delicate` messages may go anywhere, and `compromising` ones only to files and databases, and to " +
        "programs, on this machine. A daemon's `WriteLine` goes to a log, so it's as anywhere; under `meep run`, your own terminal " +
        "may have up to `classified`.\n\n" +
        "Whatever it says, nothing from `compromising` up goes to another machine unencrypted; sending a " +
        "`classified` one needs `meep.sensitivity.send:classified` too; and nothing lets a `grave` message out.";

    private const string Proof =
        "**@proof** (modifier): how a gate's credentials must have been proven, not only presented. `signed` accepts a " +
        "signed request, a connection's proof or TLS, and refuses a bearer credential; `request`, `connection` or `tls` " +
        "needs that kind, and can be written more than once; `pipeline` accepts the pipeline's own credential; `any` accepts " +
        "a bearer credential too. It replaces what the verb " +
        "needs by default (`Authorise` and `Revoke` need `signed`), applies to every permission the module needs, and needs " +
        "`@permission` or a verb that requires one.";

    private const string Holds =
        "**#holds** (directive): which of Meep's own permissions this pipeline starts with, such as " +
        "`#holds meep.files.read \"meep.files.write:~/notes/**\"`, or `#holds none`. A pipeline's own credential holds every " +
        "`meep.files.*`, `meep.network.*` and `meep.scripts.run` permission if it's yours or signed by a key you trust, and " +
        "none if nobody vouches for it; `#holds` keeps only what it lists, with scopes as narrow as you like. Every message " +
        "its sources emit holds what the pipeline does.";

    private const string ModuleTrust =
        "**@trust** (modifier): what the messages this module makes, and everything made from them, are trusted with of " +
        "what was verified before them, for text from outside that shouldn't steer your permissions: `@trust=none`, a " +
        "permission's name, or names in quotes separated by spaces, each with a scope if it has one, as in " +
        "`@trust=\"meep.files.write:~/inbox/** ReadNotes\"`. Trusted with a permission, a message may choose a target for " +
        "it, such as the file a `{msg…}` hole names or the address a script fetches, and pass a gate on it. A target the " +
        "pipeline names in full, such as `Save \"~/requests.log\"`, needs only that the pipeline holds it, so text from outside " +
        "can trigger it. A credential verified below it, as by `Verify`, isn't narrowed, so it can vouch for them again, " +
        "up to what it holds itself. Verbs that bring in text from outside, such as `Listen`, `Fetch` from the web and the " +
        "replies `Send` gets, are trusted with nothing by default: `@trust` lists what to trust them with, and " +
        "`@trust=all` trusts them with everything.";

    // What @permission does, and the gate on this line: its @permission names and what its verb always needs.
    private static string Gate(string line, ModuleRegistry registry)
    {
        var markdown = new StringBuilder(
            "**@permission** (modifier): a gate. A message reaches this module only if every line of its family passes " +
            "through a verified credential holding the permission; otherwise it becomes a `PermissionDenied` error, which " +
            "follows the error policy. Write it more than once to need several. On a source, the pipeline must hold it to start.");
        var written = System.Text.RegularExpressions.Regex.Matches(line, "@permission=(\"[^\"]*\"|[^\\s@]+)")
            .Select(m => m.Groups[1].Value.Trim('"'))
            .ToList();
        var verb = System.Text.RegularExpressions.Regex.Match(line, "^\\s*\\+?\\s*([A-Za-z_][A-Za-z0-9_.]*)").Groups[1].Value;
        var fixedNeeds = verb.Length > 0 && registry.TryGetVerb(verb, out var inflections)
            ? inflections.SelectMany(i => i.RequiredPermissions.Select(p => p.ToString())).Distinct().ToList()
            : [];
        if (written.Count + fixedNeeds.Count > 0)
        {
            markdown.Append("\n\nNeeds here: ");
            markdown.AppendJoin(", ", written.Select(p => $"`{p}`").Concat(fixedNeeds.Where(p => !written.Contains(p)).Select(p => $"`{p}` (from {verb}, can't be removed)")));
        }
        return markdown.ToString();
    }

    // The word of letters, digits and _ around a position, counting from 0, and where it starts, or null if the line
    // isn't there.
    private static string? WordAt(string text, int lineNumber, int character, out int at)
    {
        at = 0;
        var lines = text.Split('\n');
        if (lineNumber >= lines.Length)
            return null;
        var line = lines[lineNumber];
        var start = Math.Min(character, line.Length);
        while (start > 0 && (char.IsLetterOrDigit(line[start - 1]) || line[start - 1] == '_'))
            start--;
        var end = Math.Min(character, line.Length);
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_'))
            end++;
        at = start;
        return line[start..end];
    }

    private static void AppendParameter(StringBuilder markdown, ParameterEntry parameter)
    {
        markdown.Append($"\n- `{parameter.Name}` {parameter.Type}");
        if (parameter.Choices is { } choices)
            markdown.Append(" (").Append(string.Join(", ", choices)).Append(')');
        if (parameter.PerMessage)
            markdown.Append(", per message");
        if (parameter.Positional)
            markdown.Append(", after the verb");
        if (parameter.Required)
            markdown.Append(", required");
        else if (parameter.Default is { } value)
            markdown.Append($", default `{value}`");
        if (parameter.Description is { } about)
            markdown.Append(". ").Append(about);
    }
}

using System.Text;
using System.Text.Json.Nodes;
using Meep2.Cli;
using Meep2.Plugins;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>meep lsp, the language server for editors (step 9).</summary>
public class LanguageServerTests
{
    // Frames messages as an editor sends them, runs the server until they run out, and reads back what it sent.
    private static Task<List<JsonNode>> Converse(params JsonObject[] messages) => ConverseWith(null, messages);

    // The same, with a home folder for plugins and the trust store.
    private static async Task<List<JsonNode>> ConverseWith(Meep2.Plugins.PluginOptions? plugins, params JsonObject[] messages)
    {
        var input = new MemoryStream();
        foreach (var message in messages)
        {
            message["jsonrpc"] = "2.0";
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            input.Write(body);
        }
        return await ConverseRaw(input.ToArray(), plugins);
    }

    // Runs the server on bytes exactly as given, framing and all, and reads back what it sent.
    private static async Task<List<JsonNode>> ConverseRaw(byte[] bytes, Meep2.Plugins.PluginOptions? plugins = null)
    {
        var input = new MemoryStream(bytes);
        var output = new MemoryStream();
        await Wait.For(new LanguageServer(input, output, plugins).RunAsync(CancellationToken.None));

        var replies = new List<JsonNode>();
        var text = Encoding.UTF8.GetString(output.ToArray());
        var at = 0;
        while (at < text.Length)
        {
            var header = text.IndexOf("\r\n\r\n", at, StringComparison.Ordinal);
            var length = int.Parse(text[(at + "Content-Length: ".Length)..header], System.Globalization.CultureInfo.InvariantCulture);
            replies.Add(JsonNode.Parse(text.Substring(header + 4, length))!);
            at = header + 4 + length;
        }
        return replies;
    }

    private static byte[] Framed(string body) =>
        [.. Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n"), .. Encoding.UTF8.GetBytes(body)];

    [Test]
    public async Task Malformed_messages_are_answered_with_errors_and_the_server_carries_on()
    {
        var replies = await ConverseRaw([
            .. Framed("""{"jsonrpc":"2.0","id":1,"method":"textDocument/hover","params":{}}"""),
            .. Framed("not json"),
            .. Framed("""{"jsonrpc":"2.0","id":2,"method":"textDocument/didOpen"}"""),
            .. Framed("""{"jsonrpc":"2.0","method":"textDocument/didChange"}"""),
            .. Framed("""[1, 2]"""),
            .. Framed("""{"jsonrpc":"2.0","id":3,"method":"shutdown"}"""),
            .. Encoding.ASCII.GetBytes($"Content-Length: {JsonRpcChannel.MaxMessage + 1}\r\n\r\n"),
        ]);

        await Assert.That(replies.Count).IsEqualTo(6);
        await Assert.That(replies[0]["id"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(replies[0]["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32602);
        await Assert.That(replies[0]["error"]!["message"]!.GetValue<string>()).StartsWith("meep lsp couldn't handle textDocument/hover: ");
        await Assert.That(replies[1]["id"]).IsNull();
        await Assert.That(replies[1]["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32700);
        await Assert.That(replies[2]["id"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(replies[2]["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32602);
        await Assert.That(replies[3]["id"]).IsNull(); // [1, 2] isn't a JSON-RPC message; the didChange notification had nobody to answer
        await Assert.That(replies[3]["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32600);
        await Assert.That(replies[4]["id"]!.GetValue<int>()).IsEqualTo(3);
        await Assert.That(replies[4]["result"]).IsNull();
        await Assert.That(replies[5]["error"]!["message"]!.GetValue<string>()).IsEqualTo($"meep lsp skipped a message of {JsonRpcChannel.MaxMessage + 1} bytes: messages can be at most {JsonRpcChannel.MaxMessage}.");
    }

    [Test]
    public async Task A_message_without_a_length_it_can_follow_stops_the_server_saying_why()
    {
        var replies = await ConverseRaw([
            .. Encoding.ASCII.GetBytes("Content-Length: lots\r\n\r\n{}"),
            .. Framed("""{"jsonrpc":"2.0","id":1,"method":"shutdown"}"""),
        ]);

        await Assert.That(replies.Count).IsEqualTo(1);
        await Assert.That(replies[0]["error"]!["message"]!.GetValue<string>()).IsEqualTo("meep lsp read a message without a Content-Length it could follow, so it has stopped.");
    }

    private static JsonObject Open(string uri, string text) => new()
    {
        ["method"] = "textDocument/didOpen",
        ["params"] = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "meeplang", ["version"] = 1, ["text"] = text } },
    };

    private static JsonObject At(int id, string method, string uri, int line, int character) => new()
    {
        ["id"] = id,
        ["method"] = method,
        ["params"] = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri }, ["position"] = new JsonObject { ["line"] = line, ["character"] = character } },
    };

    [Test]
    public async Task It_reports_the_mistakes_meep_run_would_find_where_they_are()
    {
        var replies = await Converse(
            new JsonObject { ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject() },
            Open("file:///tmp/ticker.meep", "Interval 1s\n    WriteLin \"{msg.Count}\"\n"),
            new JsonObject { ["id"] = 2, ["method"] = "shutdown" },
            new JsonObject { ["method"] = "exit" });

        var capabilities = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["capabilities"]!;
        var published = replies.Single(r => r["method"]?.GetValue<string>() == "textDocument/publishDiagnostics")["params"]!;
        var diagnostic = published["diagnostics"]![0]!;
        await Assert.That(capabilities["hoverProvider"]!.GetValue<bool>()).IsTrue();
        await Assert.That(published["uri"]!.GetValue<string>()).IsEqualTo("file:///tmp/ticker.meep");
        await Assert.That(diagnostic["message"]!.GetValue<string>()).IsEqualTo("There's no module called WriteLin. Did you mean 'WriteLine'?");
        await Assert.That(diagnostic["range"]!["start"]!["line"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(diagnostic["range"]!["start"]!["character"]!.GetValue<int>()).IsEqualTo(4);
        await Assert.That(diagnostic["severity"]!.GetValue<int>()).IsEqualTo(1);
    }

    [Test]
    public async Task It_says_how_sensitive_messages_are_and_describes_clearing_them()
    {
        const string Uri = "file:///tmp/cleared.meep", Unfinished = "file:///tmp/unfinished.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s @sensitivity=compromising\n    WriteLine @clear=compromising"),
            Open(Unfinished, "Interval 1s\n    WriteLine @c"),
            At(1, "textDocument/completion", Unfinished, 1, 16),
            At(2, "textDocument/hover", Uri, 1, 16),
            At(3, "textDocument/hover", Uri, 1, 6));

        string Hover(int id) => replies.Single(r => r["id"]?.GetValue<int>() == id)["result"]!["contents"]!["value"]!.GetValue<string>();
        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(labels).Contains("@clear");
        await Assert.That(Hover(2)).StartsWith("**@clear** (modifier): the most sensitive message that may leave the pipeline here");
        await Assert.That(Hover(3)).Contains("Sensitivity: up to compromising, from Interval on line 1.");
    }

    [Test]
    public async Task It_completes_and_describes_permission_gates()
    {
        const string Uri = "file:///tmp/gated.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s\n    WriteLine \"x\" @permission=ReadNotes @permission=\"WriteNotes:~/notes/**\" @"),
            At(1, "textDocument/completion", Uri, 1, 77),
            At(2, "textDocument/hover", Uri, 1, 22));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(labels).Contains("@permission");
        var hover = replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(hover).StartsWith("**@permission** (modifier): a gate.");
        await Assert.That(hover).EndsWith("Needs here: `ReadNotes`, `WriteNotes:~/notes/**`");
    }

    [Test]
    [Arguments("msg.Event == ", "changed,created,deleted,found")]
    [Arguments("msg.Event != del", "changed,created,deleted,found")]
    [Arguments("fam.Files?.Event==", "changed,created,deleted,found")]
    [Arguments("msg is AuditFinding and msg.Severity >= ", "broken,notice,weak")]
    [Arguments("msg.Path == ", "")]
    public async Task It_offers_the_choices_of_a_member_being_compared(string condition, string expected)
    {
        const string Uri = "file:///tmp/choices.meep";
        var line = "    Where " + condition;
        var replies = await Converse(
            Open(Uri, "Watch \"/tmp\" as Files\n" + line),
            At(1, "textDocument/completion", Uri, 1, line.Length));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(string.Join(",", labels)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("msg.stage >= ", "draft,Stage[\"in review\"],Stage.final,Step.final,plan")]
    [Arguments("msg.stage >= Stage.", "draft,final")]
    [Arguments("msg.stage >= Stage.fi", "draft,final")]
    [Arguments("msg.Event == ", "changed,created,deleted,found")]
    public async Task It_offers_the_choices_a_pipeline_declares(string condition, string expected)
    {
        const string Uri = "file:///tmp/stages.meep";
        var line = "    Where " + condition;
        var replies = await Converse(
            Open(Uri, "choices Stage = draft, 'in review', final\nchoices Step = plan, final\nWatch \"/tmp\"\n" + line),
            At(1, "textDocument/completion", Uri, 3, line.Length));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(string.Join(",", labels.Order(StringComparer.OrdinalIgnoreCase))).IsEqualTo(string.Join(",", expected.Split(',').Order(StringComparer.OrdinalIgnoreCase)));
    }

    [Test]
    public async Task It_leaves_scripts_own_text_alone()
    {
        const string Uri = "file:///tmp/scripted.meep";
        var replies = await Converse(
            Open(Uri, "script Shout lua\n    local Interval = 1\nInterval 1s\n    Run lua'return Interval'"),
            At(1, "textDocument/completion", Uri, 1, 10),
            At(2, "textDocument/hover", Uri, 1, 11),
            At(3, "textDocument/hover", Uri, 2, 2),
            At(4, "textDocument/completion", Uri, 3, 22),
            At(5, "textDocument/completion", Uri, 2, 0));

        JsonNode? Result(int id) => replies.Single(r => r["id"]?.GetValue<int>() == id)["result"];
        await Assert.That(Result(1)!["items"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(Result(2)).IsNull();
        await Assert.That(Result(3)!["contents"]!["value"]!.GetValue<string>()).StartsWith("**Interval**");
        await Assert.That(Result(4)!["items"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(Result(5)!["items"]!.AsArray().Count).IsGreaterThan(0);
    }

    [Test]
    public async Task It_completes_and_describes_proof_and_says_Authorize_is_Authorise()
    {
        const string Uri = "file:///tmp/proven.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s\n    Authorize permission=\"ReadNotes\" @proof=signed @"),
            At(1, "textDocument/completion", Uri, 1, 55),
            At(2, "textDocument/hover", Uri, 1, 40),
            At(3, "textDocument/hover", Uri, 1, 6));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(labels).Contains("@proof");
        var proof = replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(proof).StartsWith("**@proof** (modifier):");
        var verb = replies.Single(r => r["id"]?.GetValue<int>() == 3)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(verb).StartsWith("**Authorize** (step), another name for **Authorise**");
        await Assert.That(verb).Contains("Always needs `AuthorisePermission`");
    }

    [Test]
    public async Task It_completes_and_describes_trust_on_a_module_apart_from_the_holds_directive()
    {
        const string Uri = "file:///tmp/narrowed.meep";
        var replies = await Converse(
            Open(Uri, "#holds meep.files.read\nInterval 1s @trust=none @"),
            At(1, "textDocument/completion", Uri, 1, 26),
            At(2, "textDocument/hover", Uri, 1, 14),
            At(3, "textDocument/hover", Uri, 0, 2));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(labels).Contains("@trust");
        var modifier = replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(modifier).StartsWith("**@trust** (modifier):");
        var directive = replies.Single(r => r["id"]?.GetValue<int>() == 3)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(directive).StartsWith("**#holds** (directive):");
    }

    [Test]
    public async Task How_sensitive_a_line_is_can_be_completed_and_hovered_over()
    {
        const string Uri = "file:///tmp/marked.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s @sensitivity=delicate @\nInterval 1s @lower=benign @expose=\"fam.X.Y\""),
            At(1, "textDocument/completion", Uri, 0, 35),
            At(2, "textDocument/hover", Uri, 0, 16),
            At(3, "textDocument/hover", Uri, 1, 14),
            At(4, "textDocument/hover", Uri, 1, 29));

        var labels = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>());
        await Assert.That(labels).Contains("@sensitivity");
        await Assert.That(labels).Contains("@lower");
        await Assert.That(labels).Contains("@expose");
        string Hover(int id) => replies.Single(r => r["id"]?.GetValue<int>() == id)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(Hover(2)).StartsWith("**@sensitivity** (modifier):");
        await Assert.That(Hover(3)).StartsWith("**@lower** (modifier):");
        await Assert.That(Hover(4)).StartsWith("**@expose** (modifier):");
    }

    [Test]
    public async Task It_completes_template_names_and_says_which_a_name_with_holes_can_render()
    {
        using var folder = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "mail"));
        Directory.CreateDirectory(Path.Combine(folder.Path, ".hidden"));
        File.WriteAllText(Path.Combine(folder.Path, "mail", "order.html.liquid"), "order");
        File.WriteAllText(Path.Combine(folder.Path, "mail", "refund.html.liquid"), "refund");
        File.WriteAllText(Path.Combine(folder.Path, "morning.md.liquid"), "morning");
        File.WriteAllText(Path.Combine(folder.Path, ".hidden", "secret.liquid"), "secret");
        var path = Path.Combine(folder.Path, "shop.meep");
        const string Text = "Interval 1s\n    Render \"mail/{msg.Payload}.html.liquid\"\n    Render \"missing.liquid\"";
        File.WriteAllText(path, Text);
        var uri = new Uri(path).AbsoluteUri;
        var typing = new Uri(Path.Combine(folder.Path, "typing.meep")).AbsoluteUri;

        var replies = await Converse(
            Open(uri, Text),
            Open(typing, "Interval 1s\n    Render \"ma"),
            At(1, "textDocument/completion", typing, 1, 15),
            At(2, "textDocument/hover", uri, 1, 16));

        var items = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray();
        await Assert.That(items.Select(i => i!["label"]!.GetValue<string>())).IsEquivalentTo(["mail/order.html.liquid", "mail/refund.html.liquid", "morning.md.liquid"]);
        await Assert.That(items[0]!["detail"]!.GetValue<string>()).IsEqualTo("text/html");
        var hover = replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(hover).Contains("`mail/*.html.liquid` can render:");
        await Assert.That(hover).Contains("- `mail/refund.html.liquid`");
        var problems = replies.Where(r => r["method"]?.GetValue<string>() == "textDocument/publishDiagnostics")
            .SelectMany(r => r["params"]!["diagnostics"]!.AsArray()).Select(d => d!["message"]!.GetValue<string>());
        await Assert.That(problems).Contains(p => p.Contains("There's no template missing.liquid", StringComparison.Ordinal));
    }

    [Test]
    public async Task It_warns_about_a_permission_the_trust_store_doesnt_define()
    {
        using var home = new TemporaryFolder();
        var folder = Meep2.Security.TrustFolder.In(home.Path);
        folder.Create();
        File.WriteAllText(folder.Permissions, "#permission ReadNotes\n");
        const string Uri = "file:///tmp/gated.meep";

        var replies = await ConverseWith(new Meep2.Plugins.PluginOptions { Home = home.Path },
            Open(Uri, "#permission Fresh\nInterval 1s\n    WriteLine \"x\" @permission=ReadNotes @permission=Raednotes\n"));

        var diagnostics = replies.Single(r => r["method"]?.GetValue<string>() == "textDocument/publishDiagnostics")["params"]!["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(2);
        await Assert.That(diagnostics.All(d => d!["severity"]!.GetValue<int>() == 2)).IsTrue();
        await Assert.That(diagnostics[0]!["message"]!.GetValue<string>()).StartsWith("Fresh isn't defined in this machine's trust store");
        var misspelt = diagnostics[1]!;
        await Assert.That(misspelt["message"]!.GetValue<string>()).StartsWith("Raednotes isn't defined in this machine's trust store (permissions.meep), so any trusted authority confers it");
        await Assert.That(misspelt["range"]!["start"]!["line"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(misspelt["range"]!["start"]!["character"]!.GetValue<int>()).IsEqualTo(40);
    }

    [Test]
    public async Task It_warns_about_a_meep_name_that_isnt_one_of_meeps_own_with_or_without_a_store()
    {
        const string Uri = "file:///tmp/meeps.meep";
        var replies = await Converse(
            Open(Uri, "#holds meep.files.read\nInterval 1s\n    WriteLine \"x\" @permission=meep.files.read @permission=meep.file.read\n    Save \"x.txt\"\n"),
            At(1, "textDocument/hover", Uri, 0, 3),
            At(2, "textDocument/hover", Uri, 3, 6));

        var diagnostics = replies.Single(r => r["method"]?.GetValue<string>() == "textDocument/publishDiagnostics")["params"]!["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0]!["message"]!.GetValue<string>()).StartsWith("Meep has no permission called meep.file.read");
        var hover = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(hover).StartsWith("**#holds** (directive):");
        var save = replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(save).Contains("Checks meep.files.write, on each file it writes.").Because("[ChecksPermission] is shown for tools (Q315)");
    }

    [Test]
    public async Task It_completes_verbs_modifiers_and_message_types_and_describes_verbs()
    {
        const string Uri = "file:///tmp/edit.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s\n    Where msg is \n    WriteLine \"x\" @\nInter"),
            At(1, "textDocument/completion", Uri, 3, 5),
            At(2, "textDocument/completion", Uri, 2, 19),
            At(3, "textDocument/completion", Uri, 1, 17),
            At(4, "textDocument/hover", Uri, 0, 3));

        string[] Labels(int id) => [.. replies.Single(r => r["id"]?.GetValue<int>() == id)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>())];
        var hover = replies.Single(r => r["id"]?.GetValue<int>() == 4)["result"]!["contents"]!["value"]!.GetValue<string>();
        await Assert.That(Labels(1)).Contains("Interval");
        await Assert.That(Labels(1)).Contains("template");
        await Assert.That(Labels(2)).Contains("@bypass");
        await Assert.That(Labels(3)).Contains("Tick");
        await Assert.That(hover).Contains("**Interval** (source)");
        await Assert.That(hover).Contains("`Interval.Interval`: Emits a Tick every period, or at the times a schedule names");
        await Assert.That(hover).Contains("- `schedule` duration or schedule, after the verb, required. How long between ticks, as in 5m, or when to tick");
        await Assert.That(hover).Contains("- `count-start` number, default `1`. The number of the first tick");
        await Assert.That(hover).Contains("- `payload` text, UUID, RandomInt or RandomFloat. What to put in each tick");
    }

    [Test]
    public async Task It_completes_book_names_in_a_value_that_takes_a_book()
    {
        const string Uri = "file:///tmp/books.meep";
        var replies = await Converse(
            Open(Uri, "Interval 1s\n    Enumerate \"Common P\n    WriteLine \"Co"),
            At(1, "textDocument/completion", Uri, 1, 24),
            At(2, "textDocument/completion", Uri, 2, 17));

        var books = replies.Single(r => r["id"]?.GetValue<int>() == 1)["result"]!["items"]!.AsArray();
        var passwords = books.Single(i => i!["label"]!.GetValue<string>() == "Common Passwords")!;
        var edit = passwords["textEdit"]!;
        string[] notBooks = [.. replies.Single(r => r["id"]?.GetValue<int>() == 2)["result"]!["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>())];
        await Assert.That(books.Select(i => i!["label"]!.GetValue<string>())).Contains("ISO 3166");
        await Assert.That(edit["newText"]!.GetValue<string>()).IsEqualTo("Common Passwords");
        await Assert.That(edit["range"]!["start"]!["character"]!.GetValue<int>()).IsEqualTo(15);
        await Assert.That(edit["range"]!["end"]!["character"]!.GetValue<int>()).IsEqualTo(24);
        await Assert.That(notBooks).DoesNotContain("Common Passwords");
    }

    [Test]
    public async Task It_checks_plugins_verbs_from_the_cache_without_downloading_anything()
    {
        using var lab = new PluginLab();
        lab.Options = lab.Options with { NuGetSources = [lab.SignedFeed()] };
        const string Shout = """
            #plugin nuget:Meep2.TestPlugin 1.0.0
            Interval 10ms count=1
                Shout "tick"
            """;
        var installed = await lab.RunAsync(Shout, new PluginCatalog()); // meep run installs it into the cache
        var server = new LanguageServer(Stream.Null, Stream.Null, lab.Options);
        var path = Path.Combine(lab.Path, "shout.meep");

        var good = await server.CheckAsync("file:///shout.meep", path, Shout, CancellationToken.None);
        var misspelt = await server.CheckAsync("file:///shout.meep", path, Shout.Replace("Shout \"", "Shuot \""), CancellationToken.None);
        var missing = await server.CheckAsync("file:///other.meep", path, "#plugin nuget:Meep2.Absent 1.0.0\nInterval 1s\n    WriteLine \"x\"\n", CancellationToken.None);

        await Assert.That(installed.AllErrors).IsEmpty();
        await Assert.That(good.Select(d => d.Message)).IsEmpty();
        await Assert.That(misspelt.Select(d => d.Message)).Contains("There's no module called Shuot. Did you mean 'Shout'?");
        await Assert.That(missing.Select(d => d.Message)).Contains("nuget:Meep2.Absent 1.0.0 isn't in Meep's cache, and plugins aren't downloaded while editing. Run the pipeline once to install it.");
        await Assert.That(missing[0].Span.Line).IsEqualTo(1); // on its #plugin line
    }
}

using System.Text.Json;

namespace Meep.Agents;

/// <summary>The small, stateless JSON-RPC shapes <see cref="ServeMcp"/> writes.</summary>
internal static class McpJson
{
    /// <summary>The newest MCP revision this server speaks; an <c>initialize</c> client may negotiate an older one.</summary>
    public const string ProtocolVersion = "2026-07-28";

    /// <summary><c>initialize</c>: the negotiated revision, the tools capability, and this server's name and version.</summary>
    public static byte[] Initialize(string id, string protocolVersion, string name, string version) => Build(writer =>
    {
        Start(writer, id);
        writer.WriteStartObject("result");
        writer.WriteString("protocolVersion", protocolVersion);
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("tools");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartObject("serverInfo");
        writer.WriteString("name", name);
        writer.WriteString("version", version);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    /// <summary>
    /// <c>server/discover</c>, the 2026-07-28 revision's stateless replacement for <c>initialize</c>. The server's identity
    /// travels in <c>_meta</c>, as that revision says, and the result is cacheable for no time at all.
    /// </summary>
    public static byte[] Discover(string id, string name, string version) => Build(writer =>
    {
        Start(writer, id);
        writer.WriteStartObject("result");
        writer.WriteStartArray("supportedVersions");
        writer.WriteStringValue(ProtocolVersion);
        writer.WriteEndArray();
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("tools");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteNumber("ttlMs", 0);
        writer.WriteString("cacheScope", "private");
        writer.WriteStartObject("_meta");
        writer.WriteStartObject("io.modelcontextprotocol/serverInfo");
        writer.WriteString("name", name);
        writer.WriteString("version", version);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    /// <summary><c>tools/list</c>: the declared tools, passed through as they were written.</summary>
    public static byte[] Tools(string id, JsonElement tools) => Build(writer =>
    {
        Start(writer, id);
        writer.WriteStartObject("result");
        writer.WritePropertyName("tools");
        tools.WriteTo(writer);
        writer.WriteNumber("ttlMs", 0);
        writer.WriteString("cacheScope", "private");
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    /// <summary><c>ping</c>: an empty result.</summary>
    public static byte[] Empty(string id) => Build(writer =>
    {
        Start(writer, id);
        writer.WriteStartObject("result");
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    /// <summary>A <c>tools/call</c> result: one text block, and whether the pipeline treated it as an error.</summary>
    public static byte[] Text(string id, string text, bool isError) => Build(writer =>
    {
        Start(writer, id);
        writer.WriteStartObject("result");
        writer.WriteStartArray("content");
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteBoolean("isError", isError);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    /// <summary>A JSON-RPC error. <paramref name="id"/> is null for a request whose id couldn't be read.</summary>
    public static byte[] Error(string? id, int code, string message) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        WriteId(writer, id);
        writer.WriteStartObject("error");
        writer.WriteNumber("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private static void Start(Utf8JsonWriter writer, string id)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        WriteId(writer, id);
    }

    // The request's id is raw JSON so a number stays a number and a string stays a string, as JSON-RPC requires.
    private static void WriteId(Utf8JsonWriter writer, string? id)
    {
        writer.WritePropertyName("id");
        if (id is null)
        {
            writer.WriteNullValue();
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(id);
            document.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            writer.WriteStringValue(id);
        }
    }

    private static byte[] Build(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            write(writer);
        return buffer.ToArray();
    }
}

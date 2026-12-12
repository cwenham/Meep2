using System.Text.Json;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep.Agents;

/// <summary>The tools <see cref="ServeMcp"/> advertises, read from its <c>tools=</c> file or <c>json:</c> text.</summary>
/// <remarks>
/// The file is an array of MCP tool objects, the same shape a client expects, so there is no translation to explain.
/// The schema is passed through as written; only the array, the object shape and the names are checked.
/// </remarks>
internal sealed class McpTools
{
    private McpTools(JsonElement list) => List = list;

    /// <summary>The array of tool objects, ready to write into <c>tools/list</c>.</summary>
    public JsonElement List { get; }

    /// <summary>
    /// Reads and validates the tools. A file path is demanded through <see cref="ModuleContext.DemandFile"/> before it is
    /// opened, so a pipeline without <c>meep.files.read</c> can't use one. Inline JSON needs no file permission.
    /// </summary>
    public static McpTools Load(ServeMcpParameters parameters, ModuleContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parameters.Tools))
            throw new InvalidOperationException("Serve.MCP needs tools= with a file path, or json: and the tools inline.");

        string json;
        if (parameters.Tools.StartsWith("json:", StringComparison.Ordinal))
        {
            json = parameters.Tools["json:".Length..];
        }
        else
        {
            var path = PathOf(parameters);
            context.DemandFile(MeepPermissions.FilesRead, null, path, writtenInFull: true);
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Serve.MCP couldn't read its tools file at {path}: {exception.Message}", exception);
            }
        }
        return Parse(json, cancellationToken);
    }

    /// <summary>The tools' path, refusing a relative one: relative paths follow the working folder today (Q647).</summary>
    private static string PathOf(ServeMcpParameters parameters)
    {
        var tools = parameters.Tools;
        if (string.IsNullOrWhiteSpace(tools))
            throw new InvalidOperationException("Serve.MCP needs tools= with a file path, or json: and the tools inline.");

        if (Path.IsPathRooted(tools))
            return Path.GetFullPath(tools);

        if (!string.IsNullOrWhiteSpace(parameters.Root))
        {
            if (!Path.IsPathRooted(parameters.Root))
                throw new InvalidOperationException($"Serve.MCP's root= must be an absolute path, not '{parameters.Root}'.");
            var root = Path.GetFullPath(parameters.Root);
            var path = Path.GetFullPath(Path.Combine(root, tools));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var inside = root.EndsWith(Path.DirectorySeparatorChar)
                ? path.StartsWith(root, comparison)
                : path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
            if (!inside)
                throw new InvalidOperationException($"Serve.MCP's tools= path '{tools}' is outside root= '{parameters.Root}'.");
            return path;
        }

        throw new InvalidOperationException(
            $"Serve.MCP's tools= must be an absolute path, or relative to root=, not '{tools}'. A relative path would follow the working folder rather than the pipeline's.");
    }

    private static McpTools Parse(string json, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Serve.MCP's tools must be a JSON array of tool objects.");

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in root.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tool.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Each tool in Serve.MCP's tools must be a JSON object.");
                if (!tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || !WellFormed(name.GetString()!))
                    throw new InvalidOperationException("Each tool in Serve.MCP's tools needs a name of 1–128 letters, digits, '_', '-' or '.'.");
                if (!names.Add(name.GetString()!))
                    throw new InvalidOperationException($"Serve.MCP's tools have more than one tool named '{name.GetString()}'.");
                if (!tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"Serve.MCP's tool '{name.GetString()}' needs an inputSchema object.");
            }

            return new McpTools(root.Clone());
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Serve.MCP's tools aren't valid JSON: {exception.Message}", exception);
        }
    }

    private static bool WellFormed(string name)
    {
        if (name.Length is 0 or > 128)
            return false;
        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.'))
                return false;
        }
        return true;
    }
}

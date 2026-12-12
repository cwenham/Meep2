using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep.Agents;

/// <summary>What a model answered, as a message a pipeline can read, filter or reply with.</summary>
/// <param name="Text">The whole answer.</param>
/// <param name="Model">The model that answered, such as <c>deepseek-flash</c>.</param>
/// <param name="Provider">The wire format: <c>openai</c> or <c>anthropic</c>.</param>
/// <param name="FinishReason">Why it stopped, such as <c>stop</c> or <c>length</c>, if the provider said.</param>
/// <param name="Usage">What it cost in tokens.</param>
public sealed record ModelReply(string Text, string Model, string Provider, string? FinishReason, TokenUsage Usage) : Message, IHasText;

/// <summary>One piece of a streamed answer, when Prompt was asked for deltas.</summary>
/// <param name="Text">The piece.</param>
/// <param name="AnswerId">Groups the pieces of one answer.</param>
public sealed record ModelDelta(string Text, string AnswerId) : Message;

/// <summary>One tool the model asked to call. Prompt doesn't run a tool loop yet; a pipeline can handle it.</summary>
/// <param name="CallId">The model's ID for the call.</param>
/// <param name="Name">The tool's name.</param>
/// <param name="Arguments">Its arguments as raw JSON.</param>
public sealed record ModelToolCall(string CallId, string Name, string Arguments) : Message;

/// <summary>A tool call an MCP client made, waiting for the pipeline's answer.</summary>
/// <param name="Name">The tool's name, as declared in the tools file.</param>
/// <param name="Arguments">The arguments as raw JSON, kept whole for logging and for <c>Send</c>.</param>
/// <param name="CallId">The JSON-RPC request's id, as raw JSON, so the answer can echo its type.</param>
/// <remarks>
/// <para>
/// The arguments are untrusted input: a model or a person wrote them, and they can't choose a file or an endpoint with
/// the pipeline's permissions unless <c>@trust</c> or a <c>Verify</c> says otherwise. <see cref="TryGetMember"/> reads
/// an argument by name, so a pipeline can write <c>msg.room</c>.
/// </para>
/// <para>
/// The call carries a <see cref="IReplyLease"/> in its lease, so the ordinary <c>Send</c> answers the client. A second
/// answer is an error; a call nothing answers becomes a JSON-RPC error when the lease finishes.
/// </para>
/// </remarks>
public sealed record McpCall(string Name, string Arguments, string CallId) : Message, IHasDynamicMembers
{
    private readonly JsonElement? _arguments = ArgumentsOf(Arguments);

    /// <summary>Reads an argument by name, so an expression can write <c>msg.room</c>. Names are case-sensitive.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        if (_arguments is { ValueKind: JsonValueKind.Object } arguments && arguments.TryGetProperty(name, out var member))
        {
            value = member;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>The names of the arguments, for a script to iterate over them.</summary>
    IEnumerable<string> IHasDynamicMembers.MemberNames =>
        _arguments is { ValueKind: JsonValueKind.Object } arguments
            ? arguments.EnumerateObject().Select(property => property.Name)
            : [];

    // Parsed once and detached from the document, so TryGetMember doesn't parse every argument read and the
    // JsonDocument's pooled memory is released straight away.
    private static JsonElement? ArgumentsOf(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return null;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What a call cost in tokens; cached input is part of <paramref name="Input"/> and named for the budget.</summary>
/// <param name="Input">Input tokens.</param>
/// <param name="Output">Output tokens.</param>
/// <param name="CachedInput">Input tokens served from a cache, if the provider says.</param>
public readonly record struct TokenUsage(int Input, int Output, int? CachedInput);

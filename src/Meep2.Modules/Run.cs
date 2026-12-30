using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Runs a script for each message, sandboxed, and emits what it returns. In Meeplang: <c>Run lua'return msg.size / 1024'</c>,
/// <c>Run Fahrenheit</c> for a named script, or <c>Run</c> with <c>script = lua:</c> and the script's lines under it.
/// </summary>
/// <remarks>
/// <para>
/// What the script returns becomes a message: the message it was given, passed on as it is; text, a number, a
/// boolean, a list or a table, as JSON; or, for <c>nil</c>, nothing, so a script can filter as well as compute.
/// </para>
/// <para>
/// A script reads the message as <c>msg</c>. It can't change the message, or write anything: what it makes goes in what
/// it returns, for the modules after it. What it may read or fetch is what its message holds and its <c>holds=</c>
/// allows (scripts.md). <c>holds=</c>, <c>timeout=</c> and <c>memory=</c> on Run's line are for the script it runs;
/// <c>holds=</c> only for one written there, since a named script has its own. A script whose <c>holds=</c> lists
/// <c>meep.network.send</c> may return a page it fetched, so the loader counts it as bringing in text from outside: what
/// Run makes is trusted with nothing verified before it unless Run's line says <c>@trust</c> (lineage-holds.md, Q373).
/// </para>
/// <para>
/// Every message needs <c>meep.scripts.run</c> for the script's language, and the pipeline must hold it for Run to
/// start. A script that fails, runs out of time or memory, or returns what can't go in a message, makes an error, which
/// follows the error policy; one its checks refused, and it didn't catch, makes a <see cref="SDK.Security.PermissionDenied"/>.
/// </para>
/// </remarks>
[Verb("Run")]
[StubbedWhenDry(DryRun.Outlets)]
[EmitsInput]
[Emits(typeof(JsonMessage))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Run(RunParameters parameters) : AInflection<Message>
{
    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var result = parameters.Script.Run(message, context);
        switch (result)
        {
            case null:
                break;
            case Message returned when ReferenceEquals(returned, message):
                context.Emit(message);
                break;
            case Message:
                throw new InvalidOperationException($"{parameters.Script.Name} returned another message than the one it was given; Run can pass on only that one, or make one of text, numbers, lists and tables.");
            default:
                context.Emit(new JsonMessage(JsonSerializer.SerializeToElement(ToJson(result, parameters.Script.Name))));
                break;
        }
        return ValueTask.CompletedTask;
    }

    // What a script returned, as JSON: text, numbers and booleans as themselves, lists as arrays, tables with text keys
    // as objects, and JSON read from the message as it is. Messages and other objects can't go in.
    private static JsonNode? ToJson(object? value, string script) => value switch
    {
        null => null,
        JsonElement json => JsonNode.Parse(json.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        decimal number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        IDictionary<string, object?> table => new JsonObject(table.Select(field => KeyValuePair.Create(field.Key, ToJson(field.Value, script)))),
        IReadOnlyDictionary<string, string> strings => new JsonObject(strings.Select(field => KeyValuePair.Create(field.Key, (JsonNode?)JsonValue.Create(field.Value)))),
        Message => throw new InvalidOperationException($"{script} returned a table holding a message; a message can't go inside another."),
        IEnumerable items and not IDictionary => new JsonArray([.. items.Cast<object?>().Select(item => ToJson(item, script))]),
        _ => throw new InvalidOperationException($"{script} returned a {value.GetType().Name}, which can't go in a message: return text, numbers, booleans, lists and tables, or JSON from the message."),
    };
}

/// <summary>Parameters for <see cref="Run"/>.</summary>
public sealed record RunParameters
{
    /// <summary>The script: written on Run's line as <c>lua'…'</c>, under it as <c>script = lua:</c>, or named.</summary>
    [Positional]
    public required EmbeddedScript Script { get; init; }
}

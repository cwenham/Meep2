using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Reads a message's content as JSON and emits a <see cref="JsonMessage"/> for each value a JSONPath query matches.
/// In Meeplang: <c>Extract "$.departures[*]"</c>. Extract's other inflections are chosen by the parameter a line gives
/// instead of a JSONPath: <c>split=</c>, <c>regex=</c>, <c>xpath=</c> or <c>csv=</c> (extract.md, Q654).
/// </summary>
[Verb("Extract", Inflection = "JSON", Usage = "takes one of a JSONPath, split=, regex=, xpath= or csv=, so it knows how to read the text, as in Extract \"$.items[*]\" or Extract split=lines. To read it two ways, put one Extract under another")]
[Emits(typeof(JsonMessage))]
[Sensitivity(Sensitivity.Benign)]
public sealed class ExtractJson(ExtractJsonParameters parameters) : AInflection<IHasText>
{
    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        JsonElement root;
        try
        {
            var source = ExtractText.Source(message, parameters.From);
            switch (source)
            {
                case JsonMessage json:
                    root = json.Value;
                    break;
                case JsonElement element:
                    root = element;
                    break;
                case HttpResponse response:
                    root = Parse(response.Body);
                    break;
                default:
                    if (ExtractText.Of(source) is not { } text)
                        return;
                    root = Parse(text);
                    break;
            }
        }
        catch (JsonException exception)
        {
            context.EmitError($"Extract needs JSON, but couldn't read it: {exception.Message}", exception);
            return;
        }

        foreach (var match in parameters.Path.Select(root))
        {
            await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
            context.Emit(new JsonMessage(match));
        }
    }

    // Clone so the result doesn't depend on the document's pooled memory, which is returned on dispose.
    private static JsonElement Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonElement Parse(ReadOnlyMemory<char> json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>Parameters for <see cref="ExtractJson"/>.</summary>
public sealed record ExtractJsonParameters
{
    /// <summary>The JSONPath query, such as <c>$.departures[*]</c>; <c>$</c> is the whole value.</summary>
    [Positional]
    public required JsonPath Path { get; init; }

    /// <summary>
    /// What to read instead of the message's own content, worked out for each message, as <c>from=msg.body</c>. JSON
    /// is read as it is; text is read as JSON. Nothing is extracted when it's null.
    /// </summary>
    public Computed<object?>? From { get; init; }
}

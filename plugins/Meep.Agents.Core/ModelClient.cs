using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Meep.Agents.Core;

/// <summary>What a prompt asks a model for, after the connection and its key are known.</summary>
public sealed record ModelRequest(string Model, string Prompt, string? System = null, int? MaxTokens = null, double? Temperature = null)
{
    /// <summary>Extra headers to send, with <c>secret:</c> values already resolved.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>What a model spent: cached input is part of Input and named for a budget.</summary>
public readonly record struct ModelUsage(int Input, int Output, int? CachedInput);

/// <summary>One piece of a streamed answer, its usage, or why it stopped.</summary>
public readonly record struct ModelEvent(string? Text, ModelUsage? Usage, string? FinishReason);

/// <summary>A provider refused or failed a request, in words a pipeline author can act on.</summary>
public sealed class ModelException(string message, int status = 0) : Exception(message)
{
    /// <summary>The HTTP status, or 0 if the request never got one.</summary>
    public int Status { get; } = status;
}

/// <summary>Sends a prompt to an OpenAI-compatible or Anthropic endpoint and reads its streamed answer.</summary>
public static class ModelClient
{
    /// <summary>
    /// Sends the request and yields each piece as it arrives. The caller accumulates the text and emits its own
    /// messages; this only reads the wire.
    /// </summary>
    public static async IAsyncEnumerable<ModelEvent> StreamAsync(
        HttpClient http,
        ConnectionProfile profile,
        string? key,
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (profile.Format == "anthropic")
        {
            await foreach (var item in AnthropicAsync(http, profile, key, request, cancellationToken).ConfigureAwait(false))
                yield return item;
        }
        else
        {
            await foreach (var item in OpenAiAsync(http, profile, key, request, cancellationToken).ConfigureAwait(false))
                yield return item;
        }
    }

    private static async IAsyncEnumerable<ModelEvent> OpenAiAsync(
        HttpClient http,
        ConnectionProfile profile,
        string? key,
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var messages = new List<Dictionary<string, string>>();
        if (!string.IsNullOrWhiteSpace(request.System))
            messages.Add(new() { ["role"] = "system", ["content"] = request.System });
        messages.Add(new() { ["role"] = "user", ["content"] = request.Prompt });

        var body = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true },
        };
        if (request.MaxTokens is { } maxTokens)
            body["max_tokens"] = maxTokens;
        if (request.Temperature is { } temperature)
            body["temperature"] = temperature;

        using var message = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint())
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        Authenticate(message, profile, key);
        ApplyHeaders(message, request.Headers);

        using var response = await SendAsync(http, message, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var stopped = false;
        await foreach (var sse in Sse.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            if (sse.Data == "[DONE]")
            {
                if (!stopped)
                    yield return new ModelEvent(null, null, "stop");
                yield break;
            }
            using var document = JsonDocument.Parse(sse.Data);
            var root = document.RootElement;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                yield return new ModelEvent(null, UsageOf(usage), null);
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                continue;
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                && content.GetString() is { Length: > 0 } text)
                yield return new ModelEvent(text, null, null);
            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() is { Length: > 0 } reason)
            {
                stopped = true;
                yield return new ModelEvent(null, null, reason);
            }
        }
    }

    private static async IAsyncEnumerable<ModelEvent> AnthropicAsync(
        HttpClient http,
        ConnectionProfile profile,
        string? key,
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens ?? profile.MaxTokens ?? 4096,
            ["messages"] = new[] { new Dictionary<string, string> { ["role"] = "user", ["content"] = request.Prompt } },
            ["stream"] = true,
        };
        if (!string.IsNullOrWhiteSpace(request.System))
            body["system"] = request.System;
        if (request.Temperature is { } temperature)
            body["temperature"] = temperature;

        using var message = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint())
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        Authenticate(message, profile, key);
        ApplyHeaders(message, request.Headers);

        using var response = await SendAsync(http, message, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var sse in Sse.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            using var document = JsonDocument.Parse(sse.Data);
            var root = document.RootElement;
            var kind = root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : sse.Name;
            switch (kind)
            {
                case "content_block_delta":
                    if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                        && delta.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                        && text.GetString() is { Length: > 0 } piece)
                        yield return new ModelEvent(piece, null, null);
                    break;
                case "message_start":
                    if (root.TryGetProperty("message", out var started) && started.TryGetProperty("usage", out var input) && input.ValueKind == JsonValueKind.Object)
                        yield return new ModelEvent(null, UsageOf(input), null);
                    break;
                case "message_delta":
                    if (root.TryGetProperty("delta", out var ended) && ended.ValueKind == JsonValueKind.Object
                        && ended.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                        yield return new ModelEvent(null, null, reason.GetString());
                    if (root.TryGetProperty("usage", out var output) && output.ValueKind == JsonValueKind.Object)
                        yield return new ModelEvent(null, UsageOf(output), null);
                    break;
                case "error":
                    throw new ModelException(ErrorMessage(root) ?? "The model endpoint reported an error.");
            }
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return response;
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.Dispose();
        throw new ModelException(Describe(status, body), status);
    }

    private static void Authenticate(HttpRequestMessage message, ConnectionProfile profile, string? key)
    {
        switch (profile.AuthStyle)
        {
            case "bearer" when key is not null:
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                break;
            case "x-api-key" when key is not null:
                message.Headers.TryAddWithoutValidation("x-api-key", key);
                break;
            case "api-key" when key is not null:
                message.Headers.TryAddWithoutValidation("api-key", key);
                break;
        }
        if (profile.Format == "anthropic")
            message.Headers.TryAddWithoutValidation("anthropic-version", profile.Version ?? "2026-10-21");
    }

    private static void ApplyHeaders(HttpRequestMessage message, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            message.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static ModelUsage UsageOf(JsonElement usage)
    {
        static int Number(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
        var input = Number(usage, "input_tokens") + Number(usage, "prompt_tokens");
        var output = Number(usage, "output_tokens") + Number(usage, "completion_tokens");
        var cached = usage.TryGetProperty("cache_read_input_tokens", out var cache) && cache.TryGetInt32(out var fromCache) ? fromCache
            : usage.TryGetProperty("prompt_tokens_details", out var details) && details.TryGetProperty("cached_tokens", out var cachedTokens) && cachedTokens.TryGetInt32(out var promptCached) ? promptCached
            : (int?)null;
        return new ModelUsage(input, output, cached);
    }

    private static string? ErrorMessage(JsonElement root) =>
        root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()
            : null;

    private static string Describe(int status, string body)
    {
        var message = body;
        try
        {
            using var document = JsonDocument.Parse(body);
            message = ErrorMessage(document.RootElement) ?? body;
        }
        catch (JsonException)
        {
            // A gateway's HTML, or nothing: the status says more than the body.
        }
        message = message.ReplaceLineEndings(" ").Trim();
        if (message.Length > 300)
            message = message[..300] + "…";
        return string.IsNullOrEmpty(message) ? $"The model endpoint answered {status}." : $"{status}: {message}";
    }
}

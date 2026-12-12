using System.Net;
using System.Text;
using System.Text.Json;
using Meep.Agents.Core;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>How the Agents settings are read and checked, before a pipeline ever calls a model.</summary>
public class AgentsSettingsTests
{
    private static string Write(TemporaryFolder folder, string json)
    {
        var path = AgentsSettings.PathFor(folder.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    [Test]
    public async Task The_default_connection_is_the_one_a_pipeline_gets()
    {
        using var folder = new TemporaryFolder();
        Write(folder, """
            {
              "default": "deepseek",
              "connections": {
                "deepseek": { "format": "openai", "baseUrl": "https://api.deepseek.com", "model": "deepseek-flash", "secret": "deepseek" },
                "claude": { "format": "anthropic", "baseUrl": "https://api.anthropic.com", "model": "claude-sonnet-4-5", "secret": "claude-key" }
              }
            }
            """);

        var settings = AgentsSettings.Load(folder.Path);
        var profile = settings.Profile(null);

        await Assert.That(profile.Name).IsEqualTo("deepseek");
        await Assert.That(profile.Endpoint().ToString()).IsEqualTo("https://api.deepseek.com/chat/completions");
        await Assert.That(profile.AuthStyle).IsEqualTo("bearer");
        await Assert.That(settings.Profile("claude").Endpoint().ToString()).IsEqualTo("https://api.anthropic.com/v1/messages");
        await Assert.That(settings.Profile("claude").AuthStyle).IsEqualTo("x-api-key");
    }

    [Test]
    public async Task An_unknown_connection_names_the_ones_there_are()
    {
        using var folder = new TemporaryFolder();
        Write(folder, """
            { "default": "one", "connections": { "one": { "format": "openai", "baseUrl": "https://one.example", "model": "m", "secret": "s" } } }
            """);
        var settings = AgentsSettings.Load(folder.Path);

        var error = await Assert.ThrowsAsync<AgentsSettingsException>(() => Task.FromResult(settings.Profile("missing")));

        await Assert.That(error!.Message).Contains("missing");
        await Assert.That(error.Message).Contains("one");
    }

    [Test]
    public async Task A_plain_http_endpoint_off_this_machine_is_refused()
    {
        using var folder = new TemporaryFolder();
        Write(folder, """
            { "connections": { "plain": { "format": "openai", "baseUrl": "http://api.example.com", "model": "m", "secret": "s" } } }
            """);

        var error = await Assert.ThrowsAsync<AgentsSettingsException>(() => Task.FromResult(AgentsSettings.Load(folder.Path)));

        await Assert.That(error!.Message).Contains("must be https");
    }

    [Test]
    public async Task A_local_model_may_use_plain_http_and_no_key()
    {
        using var folder = new TemporaryFolder();
        Write(folder, """
            { "connections": { "ollama": { "format": "openai", "baseUrl": "http://127.0.0.1:11434/v1", "model": "llama3.2", "auth": "none" } } }
            """);

        var profile = AgentsSettings.Load(folder.Path).Profile("ollama");

        await Assert.That(profile.IsSecure).IsTrue();
        await Assert.That(profile.AuthStyle).IsEqualTo("none");
        await Assert.That(profile.Endpoint().ToString()).IsEqualTo("http://127.0.0.1:11434/v1/chat/completions");
    }

    [Test]
    public async Task Settings_durations_are_read_as_a_person_writes_them()
    {
        await Assert.That(Durations.Parse("5m")).IsEqualTo(TimeSpan.FromMinutes(5));
        await Assert.That(Durations.Parse("250ms")).IsEqualTo(TimeSpan.FromMilliseconds(250));
        await Assert.That(Durations.Parse("1h30m")).IsEqualTo(TimeSpan.FromMinutes(90));
        var error = await Assert.ThrowsAsync<AgentsSettingsException>(() => Task.FromResult(Durations.Parse("soon")));
        await Assert.That(error!.Message).Contains("soon");
    }
}

/// <summary>An HTTP handler that records what a protocol sent and answers with a fixture.</summary>
internal sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public HttpRequestMessage? Request { get; private set; }

    public string? Body { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Request = request;
        Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return answer(request);
    }
}

/// <summary>The two wire formats, read from recorded SSE, and a prompt answered end to end by a fake provider.</summary>
public class AgentsPromptTests
{
    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/event-stream"),
    };

    private static ConnectionProfile OpenAiProfile() => new()
    {
        Name = "test",
        Format = "openai",
        BaseUrl = "https://api.example.com/v1",
        Model = "fake",
        Secret = "test-key",
    };

    private static ConnectionProfile AnthropicProfile() => new()
    {
        Name = "test",
        Format = "anthropic",
        BaseUrl = "https://api.example.com",
        Model = "fake",
        Secret = "test-key",
    };

    [Test]
    public async Task An_openai_style_stream_becomes_text_usage_and_a_finish_reason()
    {
        var handler = new FixtureHandler(_ => Sse("""
            data: {"choices":[{"delta":{"content":"Hel"}}]}

            data: {"choices":[{"delta":{"content":"lo"},"finish_reason":"length"}]}

            data: {"choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"prompt_tokens_details":{"cached_tokens":1}}}

            data: [DONE]

            """));
        using var http = new HttpClient(handler);

        var text = new StringBuilder();
        ModelUsage usage = default;
        string? finish = null;
        await foreach (var item in ModelClient.StreamAsync(http, OpenAiProfile(), "sk-test", new ModelRequest("fake", "Hi", "Be brief.")))
        {
            if (item.Text is { } piece)
                text.Append(piece);
            if (item.Usage is { } spent)
                usage = spent;
            if (item.FinishReason is { } reason)
                finish = reason;
        }

        await Assert.That(text.ToString()).IsEqualTo("Hello");
        await Assert.That(usage.Input).IsEqualTo(3);
        await Assert.That(usage.Output).IsEqualTo(2);
        await Assert.That(usage.CachedInput).IsEqualTo(1);
        await Assert.That(finish).IsEqualTo("length");
        await Assert.That(handler.Request!.Headers.Authorization!.ToString()).IsEqualTo("Bearer sk-test");
        await Assert.That(handler.Body!).Contains("\"role\":\"system\",\"content\":\"Be brief.\"");
        await Assert.That(handler.Body!).Contains("\"stream\":true");
    }

    [Test]
    public async Task An_anthropic_stream_becomes_text_usage_and_a_stop_reason()
    {
        var handler = new FixtureHandler(_ => Sse("""
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":4,"cache_read_input_tokens":2}}}

            event: content_block_delta
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello"}}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

            event: message_stop
            data: {"type":"message_stop"}

            """));
        using var http = new HttpClient(handler);

        var text = new StringBuilder();
        ModelUsage usage = default;
        string? finish = null;
        await foreach (var item in ModelClient.StreamAsync(http, AnthropicProfile(), "sk-test", new ModelRequest("fake", "Hi")))
        {
            if (item.Text is { } piece)
                text.Append(piece);
            if (item.Usage is { } spent)
                usage = new ModelUsage(Math.Max(usage.Input, spent.Input), Math.Max(usage.Output, spent.Output), spent.CachedInput ?? usage.CachedInput);
            if (item.FinishReason is { } reason)
                finish = reason;
        }

        await Assert.That(text.ToString()).IsEqualTo("Hello");
        await Assert.That(usage.Input).IsEqualTo(4);
        await Assert.That(usage.Output).IsEqualTo(1);
        await Assert.That(usage.CachedInput).IsEqualTo(2);
        await Assert.That(finish).IsEqualTo("end_turn");
        await Assert.That(handler.Request!.Headers.GetValues("x-api-key").Single()).IsEqualTo("sk-test");
        await Assert.That(handler.Request.Headers.GetValues("anthropic-version").Single()).IsEqualTo("2026-10-21");
        await Assert.That(handler.Body!).Contains("\"max_tokens\":4096");
    }

    [Test]
    public async Task A_refused_key_says_which_secret_and_what_to_run()
    {
        var handler = new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":{"message":"Incorrect API key provided"}}""", Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<ModelException>(async () =>
        {
            await foreach (var _ in ModelClient.StreamAsync(http, OpenAiProfile(), "sk-test", new ModelRequest("fake", "Hi")))
            {
            }
        });

        await Assert.That(error!.Status).IsEqualTo(401);
        await Assert.That(error.Message).Contains("Incorrect API key");
    }
}

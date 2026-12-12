using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meep.Agents;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.Secrets;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Prompt, end to end: settings, the vault, the endpoint check, the streamed answer and the message a pipeline gets.
/// The provider is a local listener, so the wire is real but nothing leaves the machine.
/// </summary>
public class AgentsPromptEndToEndTests
{
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Test]
    public async Task A_pipeline_asks_a_model_and_emits_its_answer()
    {
        using var folder = new TemporaryFolder();
        var port = FreePort();
        var settingsPath = Path.Combine(folder.Path, "settings", "Meep.Agents.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        await File.WriteAllTextAsync(settingsPath, $$"""
            {
              "default": "test",
              "connections": {
                "test": {
                  "format": "openai",
                  "baseUrl": "http://127.0.0.1:{{port}}",
                  "model": "fake",
                  "secret": "test-key",
                  "auth": "bearer"
                }
              }
            }
            """);

        var vault = new SecretStoreOptions
        {
            Home = folder.Path,
            Wrapper = SecretWrapper.Passphrase,
            Passphrase = _ => ValueTask.FromResult("correct horse battery staple"),
            Iterations = 1_000,
        };
        await using (var store = await SecretStore.CreateAsync(vault))
            await store.SetAsync(new SecretName("test-key"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = ["pipeline:agents"] });
        await using var secrets = new SecretStoreProvider(vault);

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var authorization = new TaskCompletionSource<string?>();
        var body = new TaskCompletionSource<string?>();
        var serving = Task.Run(async () =>
        {
            var request = await listener.GetContextAsync();
            authorization.SetResult(request.Request.Headers["Authorization"]);
            using (var reader = new StreamReader(request.Request.InputStream, Encoding.UTF8))
                body.SetResult(await reader.ReadToEndAsync());
            request.Response.StatusCode = 200;
            request.Response.ContentType = "text/event-stream";
            request.Response.SendChunked = true;
            await using var writer = new StreamWriter(request.Response.OutputStream, new UTF8Encoding(false));
            await writer.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\n");
            await writer.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"lo\"},\"finish_reason\":\"stop\"}]}\n\n");
            await writer.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":2}}\n\n");
            await writer.WriteAsync("data: [DONE]\n\n");
            await writer.FlushAsync();
            request.Response.Close();
        });
        try
        {
            var received = new ConcurrentQueue<(string Module, Message Message)>();
            var errors = new ConcurrentQueue<string>();
            var registry = new ModuleRegistry()
                .AddAssembly(CoreModules.Assembly)
                .Add("Sink", () => new TestSink(received))
                .AddPlugin("Agents", typeof(Prompt).Assembly);
            var options = new PipelineOptions
            {
                Credential = PipelineCredential.Owner("a test built it"),
                MeepFolder = folder.Path,
                SecretStore = secrets.For,
                UnhandledError = e => errors.Enqueue(e.Error),
            };
            var result = new PipelineLoader(registry).Load(Script.Parse("""
                Interval 1ms count=1
                    Prompt "Say hello" connection="test"
                        Sink
                """, "agents.meep"), options);
            await Assert.That(result.Pipeline).IsNotNull();
            if (result.Pipeline is null)
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            await using (var pipeline = result.Pipeline)
                await Wait.For(pipeline.RunAsync());

            var reply = received.Select(r => r.Message).OfType<ModelReply>().SingleOrDefault()
                ?? throw new InvalidOperationException($"The pipeline didn't emit a ModelReply. It received {string.Join(", ", received.Select(r => r.Message.GetType().Name))}. Errors: {string.Join(" | ", received.Select(r => r.Message).OfType<ErrorMessage>().Select(e => e.Error))}");
            await Assert.That(reply.Text).IsEqualTo("Hello");
            await Assert.That(reply.Model).IsEqualTo("fake");
            await Assert.That(reply.Provider).IsEqualTo("openai");
            await Assert.That(reply.FinishReason).IsEqualTo("stop");
            await Assert.That(reply.Usage.Input).IsEqualTo(3);
            await Assert.That(reply.Usage.Output).IsEqualTo(2);
            await Assert.That(await authorization.Task).IsEqualTo("Bearer sk-test");
            await Assert.That(await body.Task).Contains("\"content\":\"Say hello\"");
        }
        finally
        {
            listener.Stop();
            listener.Close();
            try
            {
                await serving;
            }
            catch (ObjectDisposedException)
            {
                // The test failed before the request arrived; the listener is already closed.
            }
        }
    }
}

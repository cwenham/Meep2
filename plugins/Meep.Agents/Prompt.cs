using System.Net;
using System.Text;
using Meep.Agents.Core;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep.Agents;

/// <summary>
/// Sends a message's text, or a template worked out from it, to a model and emits what it answered. The endpoint,
/// model and key's name come from a named connection in the machine's Agents settings; the key itself comes from
/// the vault, so it never enters a pipeline, a message or an error.
/// </summary>
/// <remarks>
/// The answer and the prompt are untrusted: a model that read a web page must not be able to choose a file or an
/// endpoint with the pipeline's permissions. A person's <c>Ask</c>, or a <c>Verify</c> of a credential the answer
/// carries, is how a pipeline puts permission back below the answer.
/// </remarks>
[Verb("Prompt")]
[Emits(typeof(ModelReply))]
[Emits(typeof(ModelDelta), When = "Deltas")]
[RequiresPermission(MeepPermissions.NetworkSend)]
[ChecksPermission(MeepPermissions.NetworkSend, "the model endpoint")]
[ChecksPermission(MeepPermissions.SecretsRead, "the key it sends")]
[Untrusted]
public sealed class Prompt(PromptParameters parameters) : AInflection<Message>, IDisposable
{
    private ConnectionProfile? _profile;
    private string? _problem;
    private HttpClient? _http;

    /// <summary>Reads the settings once, before the first message, and keeps the problem for the first error.</summary>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        try
        {
            _profile = AgentsSettings.Load(context.MeepFolder).Profile(parameters.Connection);
            _profile.Validate();
        }
        catch (Exception exception) when (exception is AgentsSettingsException or IOException or UnauthorizedAccessException)
        {
            _problem = exception.Message;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (_problem is not null)
        {
            context.EmitError(_problem);
            return;
        }
        var profile = _profile!;
        string prompt;
        string? system;
        try
        {
            prompt = parameters.Prompt.Evaluate(message);
            system = parameters.System?.Evaluate(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            context.EmitError("Prompt needs something to ask. Its prompt= worked out to nothing.");
            return;
        }

        var endpoint = profile.Endpoint();
        context.DemandEndpoint(MeepPermissions.NetworkSend, message, endpoint.IdnHost, endpoint.Port, writtenInFull: true);

        var leases = new List<SecretLease>();
        try
        {
            var (key, secretName) = await KeyAsync(context, profile, leases, cancellationToken).ConfigureAwait(false);
            var headers = await HeadersAsync(context, profile, leases, cancellationToken).ConfigureAwait(false);
            var request = new ModelRequest(parameters.Model ?? profile.Model, prompt, system, parameters.MaxTokens, parameters.Temperature)
            {
                Headers = headers,
            };
            await AskAsync(message, context, profile, key, secretName, request, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentsSettingsException exception)
        {
            context.EmitError(exception.Message);
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    private async ValueTask AskAsync(
        Message message,
        ModuleContext context,
        ConnectionProfile profile,
        string? key,
        string? secretName,
        ModelRequest request,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(parameters.Timeout);
        using var firstToken = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        firstToken.CancelAfter(parameters.FirstTokenTimeout);

        var id = Guid.NewGuid().ToString("N");
        var text = new StringBuilder();
        var usage = new ModelUsage(0, 0, null);
        string? finish = null;
        var started = false;
        try
        {
            await foreach (var item in ModelClient.StreamAsync(Http(), profile, key, request, firstToken.Token).ConfigureAwait(false))
            {
                if (!started)
                {
                    started = true;
                    firstToken.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
                }
                if (item.Text is { Length: > 0 } piece)
                {
                    text.Append(piece);
                    if (parameters.Deltas)
                        context.Emit(new ModelDelta(piece, id));
                }
                if (item.Usage is { } spent)
                    usage = Merge(usage, spent);
                if (item.FinishReason is { } reason)
                    finish = reason;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !timeout.IsCancellationRequested)
        {
            context.EmitError($"{profile.DisplayName} didn't start answering within {Describe(parameters.FirstTokenTimeout)}. Try first-token-timeout= or a smaller max-tokens.");
            return;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            context.EmitError($"{profile.DisplayName} didn't answer within {Describe(parameters.Timeout)}. Try timeout= or a smaller max-tokens.");
            return;
        }
        catch (ModelException exception) when (exception.Status == 401)
        {
            var name = secretName ?? "its key";
            if (name.StartsWith("env:", StringComparison.Ordinal))
                context.EmitError($"{profile.DisplayName} refused the key in environment variable {name[4..]} (401). Check the variable and try again.");
            else
                context.EmitError($"{profile.DisplayName} refused the key in secret '{name}' (401). Run meep secrets set {name} to replace it.");
            return;
        }
        catch (ModelException exception)
        {
            var detail = key is { Length: > 0 } ? exception.Message.Replace(key, "[redacted]", StringComparison.Ordinal) : exception.Message;
            context.EmitError($"{profile.DisplayName} failed: {detail}");
            return;
        }
        catch (HttpRequestException exception)
        {
            context.EmitError($"Couldn't reach {profile.DisplayName}: {exception.Message}");
            return;
        }

        context.Emit(new ModelReply(text.ToString(), request.Model, profile.Format, finish, new TokenUsage(usage.Input, usage.Output, usage.CachedInput)));
    }

    // The key, from the vault or, for CI, the environment. The lease stays open until the request has been read.
    private async ValueTask<(string? Key, string? SecretName)> KeyAsync(
        ModuleContext context,
        ConnectionProfile profile,
        List<SecretLease> leases,
        CancellationToken cancellationToken)
    {
        if (profile.AuthStyle == "none")
            return (null, null);
        var name = parameters.Secret ?? profile.Secret
            ?? throw new AgentsSettingsException($"{profile.DisplayName} has no secret for its key. Add secret= to Prompt, or a secret to the connection.");
        if (name.StartsWith("env:", StringComparison.Ordinal))
        {
            var variable = name[4..];
            var value = Environment.GetEnvironmentVariable(variable);
            return value is { Length: > 0 }
                ? (value, name)
                : throw new AgentsSettingsException($"{profile.DisplayName} names {name}, but {variable} isn't set.");
        }
        var lease = await context.Secrets.GetAsync(name, cancellationToken).ConfigureAwait(false);
        leases.Add(lease);
        return (lease.Text, name);
    }

    // Extra headers, with a secret:name value read from the vault just before the request.
    private async ValueTask<IReadOnlyDictionary<string, string>> HeadersAsync(
        ModuleContext context,
        ConnectionProfile profile,
        List<SecretLease> leases,
        CancellationToken cancellationToken)
    {
        if (profile.Headers is null || profile.Headers.Count == 0)
            return new Dictionary<string, string>();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in profile.Headers)
        {
            if (value.StartsWith("secret:", StringComparison.Ordinal))
            {
                var lease = await context.Secrets.GetAsync(value[7..], cancellationToken).ConfigureAwait(false);
                leases.Add(lease);
                headers[name] = lease.Text;
            }
            else
            {
                headers[name] = value;
            }
        }
        return headers;
    }

    private HttpClient Http() => _http ??= new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private static ModelUsage Merge(ModelUsage held, ModelUsage spent) =>
        new(Math.Max(held.Input, spent.Input), Math.Max(held.Output, spent.Output), spent.CachedInput ?? held.CachedInput);

    private static string Describe(TimeSpan span) =>
        span.TotalSeconds < 1 ? $"{span.TotalMilliseconds:0}ms" : span.TotalMinutes < 1 ? $"{span.TotalSeconds:0.#}s" : $"{span.TotalMinutes:0.#}m";

    /// <summary>Stops the module's connections when the pipeline finishes.</summary>
    public void Dispose()
    {
        _http?.Dispose();
        _http = null;
    }
}

/// <summary>Parameters for <see cref="Prompt"/>.</summary>
public sealed record PromptParameters
{
    /// <summary>What to ask, such as <c>"Summarise: {msg.Text}"</c>.</summary>
    [Positional]
    public required Computed<string> Prompt { get; init; }

    /// <summary>A named connection in the Agents settings; never an endpoint.</summary>
    public string Connection { get; init; } = "default";

    /// <summary>A model that overrides the connection's.</summary>
    public string? Model { get; init; }

    /// <summary>The system prompt, if any.</summary>
    public Computed<string>? System { get; init; }

    /// <summary>The most tokens to ask for, if the model takes a different limit.</summary>
    public int? MaxTokens
    {
        get;
        init => field = value is > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxTokens), value, "It has to be more than 0.");
    }

    /// <summary>The sampling temperature, from 0 to 2, if the provider takes one.</summary>
    public double? Temperature
    {
        get;
        init => field = value is >= 0 and <= 2 ? value : throw new ArgumentOutOfRangeException(nameof(Temperature), value, "It has to be between 0 and 2.");
    }

    /// <summary>How long the whole answer may take; two minutes unless set.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long before the model has to have said something; 30 seconds unless set.</summary>
    public TimeSpan FirstTokenTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether to emit a <see cref="ModelDelta"/> for each piece as well as the one <see cref="ModelReply"/>.</summary>
    public bool Deltas { get; init; }

    /// <summary>A secret that overrides the connection's, or <c>env:NAME</c> for one in the environment.</summary>
    public string? Secret { get; init; }
}

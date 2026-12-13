# Agents: model calls and MCP servers

Written 11 December 2026, on the branch `agents-plugin` from `main` at `a0a3acd`. A plugin for putting messages to models and getting answers back, two MCP servers — one for Meep itself and one for tools that pipelines define — and the core additions they need. Questions are numbered from Q625. You approved the shape on 11 December; the answers below record that. The first core change, the reply lease, is built.

## The problem

A pipeline can fetch, parse, filter, learn and send, but it can't put a message to a model and get the answer back as a message. Doing it in Lua would mean every pipeline reimplementing provider APIs, server-sent events, retries, rate limits and key handling, and putting the key in the pipeline's text, where taps, recordings and state could capture it.

Two MCP servers are wanted:

- one that lets a model query and control Meep itself: what's running, what a pipeline is doing, its graph, its counts, a tap, an injection, a start or stop;
- one that offers the actions and queries a pipeline defines, so the tools are written next to the code that answers them, not in a plugin's fixed list.

The second is the interesting one. A pipeline is already a description of actions and queries; `Serve.MCP` should make that description visible to an MCP client without a second definition to keep in step.

## The idea

One plugin, `Meep.Agents`, with two verbs:

- `Prompt` sends a message's text, or a template worked out from it, to a model and emits a `ModelReply`.
- `Serve.MCP` makes a pipeline an MCP server. Its tools are declared in a JSON file; each `tools/call` becomes an `McpCall` message, and the pipeline answers with the ordinary `Send`.

Two dotnet tools sit beside the plugin:

- `meep-mcp` — the control-plane server, talking to the daemon through a public client library;
- `meep-mcp pipelines` — a gateway that connects to each pipeline's `Serve.MCP` endpoint and re-exposes its tools under a namespace.

The security shape is the important part. The plugin never holds a key. A pipeline names a secret; the host's vault supplies it; the provider adapter writes the header. Model output and MCP tool arguments are `[Untrusted]`, so they hold nothing by default: they can't choose a file or an endpoint, pass a gate, or send mail with the pipeline's permissions. That is the same lineage rule `Listen` already follows, and it is what makes a model call safe enough to use in a pipeline.

```
Claude Desktop / ChatGPT / IDE
   │  MCP (stdio or HTTPS)
   ├── meep-mcp              ──signed HTTP──▶ meep daemon ──▶ pipelines
   └── meep-mcp pipelines    ──MCP─────────▶ Serve.MCP in a pipeline ──▶ messages

Pipeline:
   Listen / Interval ──▶ Prompt ──HTTP/SSE──▶ DeepSeek / Claude / OpenAI
                            │
                            └──▶ ModelReply
```

## The shape

Three projects and two tools, in one repository:

| Project | What it is | References |
|---|---|---|
| `Meep.Agents` | The plugin: `Prompt`, `Serve.MCP`, and the public message types | `Meep2.SDK` (`Private="false" PrivateAssets="all"`), `Meep.Agents.Core` |
| `Meep.Agents.Core` | Settings model, provider adapters, SSE reader, model catalogue, MCP JSON-RPC | BCL only |
| `Meep.Agents.Cli` | The `meep-agents` dotnet tool: `connect`, `status`, `doctor`, `mcp install` | Core, `Meep2.Secrets` |
| `Meep.Agents.Mcp` | The `meep-mcp` dotnet tool: control plane and pipeline gateway | Core, `Meep2.Client`, `Meep2.Secrets`, `ModelContextProtocol` |
| `Meep.Agents.Tests` | TUnit tests, fake providers, MCP conformance | `Meep2.Meeplang`, `Meep2.Runtime`, `ModelContextProtocol` client |

`Meep.Agents.Core` contains no `[Verb]` classes, so Meep registers nothing from it. Keep its types `public` only where the CLI and the tools need them; everything else is `internal`. The plugin's verbs must be in the main assembly, since Meep doesn't scan dependencies.

The plugin is published three ways, versioned together:

- `nuget:Meep.Agents` — the plugin and its `Meep.Agents.Core` dependency, signed with `meep sign`;
- `dotnet tool install -g Meep.Agents.Cli` — `meep-agents`;
- `dotnet tool install -g Meep.Agents.Mcp` — `meep-mcp`.

A folder or GitHub release works for the plugin too, with `Meep.Agents.Core.dll` beside it in the published folder. The tools are ordinary .NET tools; code-signing them is optional, but signing the plugin is not: `meep lsp` only loads plugins that `meep run` would trust without `--dev`.

**Why the tools are separate.** A Pi is a sensor and actuator platform, not a control plane. Its `meep` binary should carry the engine and nothing else that can be installed on the machine that acts as the hub: the MCP SDK, the control tools and the setup wizard stay on the desktop or server. So `meep mcp` is deliberately not a subcommand, and `meep-mcp` references `Meep2.Client` rather than `Meep2.Daemon`, so the tool doesn't drag ASP.NET Core, Raft or Git behind it either. The plugin is the exception that proves the rule: `Serve.MCP` uses `HttpListener` from the runtime, is BCL-only, and loads only when a pipeline names it, so a Pi that exposes a sensor or actuator as a tool carries no more than that pipeline needs. The provider adapters follow the same rule: they live in `Meep.Agents`, loaded only by a pipeline that calls a model, not in `meep`.

## Prompt

```csharp
[Verb("Prompt")]
[Emits(typeof(ModelReply))]
[Emits(typeof(ModelDelta), When = "Deltas")]
[Emits(typeof(ModelToolCall), When = "Tools")]
[RequiresPermission(MeepPermissions.NetworkSend)]
[ChecksPermission(MeepPermissions.NetworkSend, "the model endpoint")]
[ChecksPermission(MeepPermissions.SecretsRead, "the key it sends")]
[Untrusted]
public sealed class Prompt(PromptParameters parameters) : AInflection<Message>
```

`[Untrusted]` is not decoration. A prompt is usually built from outside text, and the answer is outside text too. A model that has read a web page must not be able to choose `Save`'s path or `Send`'s address on the strength of what the page told it. A person's `Ask`, or a `Verify` of a credential the answer carries, is how a pipeline puts permission back below the model's answer.

### Parameters

| Parameter | Type | Notes |
|---|---|---|
| `prompt` | `[Positional] Computed<string>` | `"Summarise: {msg.Text}"` |
| `connection` | `string` = `"default"` | a named profile in the machine's settings; never an endpoint |
| `model` | `string?` | overrides the profile's model |
| `system` | `Computed<string>?` | |
| `max-tokens`, `temperature` | `int?`, `double?` | |
| `timeout`, `first-token-timeout` | `TimeSpan` | a connect failure and a model that went quiet need different messages |
| `deltas` | `bool` = `false` | the transport streams either way; this emits `ModelDelta` messages as well |
| `conversation`, `keep-turns` | `string?`, `int` = 12 | history in `context.State`, as values rather than messages |
| `tools`, `max-steps` | `string?`, `int` = 6 | MCP servers to offer the model, and the tool-loop cap |
| `secret` | `SecretName?` | overrides the profile's secret name |
| `response-format` | enum | `text` or `json_object` where the provider supports it |

Endpoints are never `Computed<string>`. A `{msg…}` hole in an endpoint would let a message choose where the key is sent, which is the one thing the secret handling is meant to prevent. `connection=` is a constant name; the profile holds the endpoint, the auth style, the default model and the secret's name. A per-line `endpoint=` may exist for a one-off, but only as a constant, and it follows the same `https://` or loopback `http://` rule as `NuGetFeeds`.

### Messages

```csharp
/// <summary>What a model answered, as a message a pipeline can read, filter or reply with.</summary>
public sealed record ModelReply(
    string Text,
    string Model,
    string Provider,
    string? FinishReason,
    TokenUsage Usage) : Message, IHasText;

/// <summary>One piece of a streamed answer, when Prompt was asked for deltas.</summary>
public sealed record ModelDelta(string Text, string Id) : Message;

/// <summary>One tool the model asked to call, for a pipeline or an MCP client to run.</summary>
public sealed record ModelToolCall(string Id, string Name, string Arguments) : Message;

/// <summary>What a call cost in tokens; cached input is part of Input, and named for the budget.</summary>
public readonly record struct TokenUsage(int Input, int Output, int? CachedInput);
```

`ModelReply` implements `IHasText`, so `{msg}` and `{msg.Text}` work, and `Send text="{msg}"` replies with the answer. `ModelDelta` is only emitted with `deltas=true`; each delta is a child of the input message and carries an `Id` that groups the deltas of one answer. Do not make each delta a copy of the last one (`with`): a message holds its ancestors, so a chain of a thousand deltas would hold all of them. One message per delta, made fresh, is the rule the guide already gives.

`ModelToolCall` is emitted whether or not the plugin runs the tool loop. With `tools=` set, `Prompt` also runs the loop; without it, a pipeline that wanted to handle tool calls itself can do so. The final `ModelReply` is emitted once, after the loop, so a pipeline doesn't have to tell partial answers from the whole one.

### Providers

Two wire formats cover the named providers and most of the ecosystem:

| Adapter | Used by | Auth | Notes |
|---|---|---|---|
| `openai` | DeepSeek, OpenAI, Azure OpenAI, OpenRouter, Groq, Together, Mistral, Ollama, LM Studio, vLLM | `Authorization: Bearer`, `api-key`, `none` | `POST {base}/chat/completions`; SSE `data:` frames; DeepSeek's `reasoning_content` is kept as a provider extension |
| `anthropic` | Claude | `x-api-key` | `POST {base}/v1/messages`; `anthropic-version: 2026-10-21`; SSE event types; `max_tokens` is required; prompt caching through `cache_control` on the system block |

OpenAI's `/v1/responses` is the better long-term API for stateful tool use, and is worth a third adapter once the two above are stable. Chat Completions is the compatible common denominator, and it's what DeepSeek, OpenRouter, Ollama and the rest implement. Azure OpenAI works through the `openai` adapter with `auth=api-key`, a deployment path in `baseUrl`, and an `api-version` query parameter.

No provider SDKs. `Anthropic.SDK` and `OpenAI` lag provider features, add dependencies to a plugin that has to load into a Pi, and hide the request shape that error messages need. `HttpClient` plus `System.Text.Json` source generation is enough, and it keeps `Meep.Agents.Core` BCL-only.

Efficiency is mostly connection discipline:

- one `SocketsHttpHandler` and `HttpClient` per module instance, made in `StartAsync` and disposed in `Dispose`, not a static cache; a static client, timer or event handler keeps a collectible plugin loaded;
- HTTP/2 with `RequestVersionOrLower`, keep-alive and `PooledConnectionLifetime = 5m`;
- `ResponseHeadersRead`, then read the SSE stream incrementally into an `ArrayBufferWriter` or a pooled buffer, never `text += delta`;
- retry only before the first token: 429, 502, 503 and 504, honouring `Retry-After`, with jitter and at most three tries. A mid-stream retry would duplicate the answer;
- report cached input tokens in `Usage`; prompt caching is the largest cost win for a repeated system prompt, and DeepSeek and OpenAI do it automatically while Anthropic needs the hint;
- a model catalogue, embedded as JSON and overridable in settings, for context windows, output limits, tool and vision support, and prices. Unknown models proceed with conservative defaults and a notice. Model names and prices move too fast to be code.

### Errors

`context.EmitError` for expected failures, with sentences written for the pipeline author:

- `"DeepSeek refused the key in secret 'deepseek' (401). Run meep secrets set deepseek to replace it."`
- `"deepseek-flash didn't answer within 90s. Try timeout= or a smaller max-tokens."`
- `"The prompt is about 210,000 tokens; deepseek-flash takes 128,000. Shorten it or use a larger-context model."`

Never put the key, the request headers or an unredacted provider body in an error. `ErrorMessage.Exception` is recorded in taps and recordings, so don't attach the `HttpRequestException` with the headers in it. A 401 is a configuration mistake, not a reason to print what was sent.

### Conversations and agents

`conversation="support"` keeps alternating role and text entries in `context.State`, capped by `keep-turns` and an approximate token budget. State restores it after a restart, as state does. Keep text, not messages: a message holds its family, and a history of messages would hold every prompt and answer's ancestors forever.

`tools="meep,weather"` names MCP servers from settings. With that set, `Prompt` runs the loop:

1. send the prompt and the tool definitions;
2. on a tool call, emit `ModelToolCall`, call the named MCP server through `ModelContextProtocol`, append the result;
3. repeat up to `max-steps`;
4. emit one `ModelReply`.

This is the agent half of the plugin, and it should land after single-turn prompts are solid. The tool loop is also where a pipeline can shoot itself: a model with a tool that starts pipelines can start pipelines. The MCP server's own `--allow` flags and Meep's gates are the control, not the prompt.

## Serve.MCP

```csharp
[Verb("Serve", Inflection = "MCP")]
[Role(VerbRole.Inlet)]
[Emits(typeof(McpCall))]
[RequiresPermission(MeepPermissions.NetworkListen)]
[ChecksPermission(MeepPermissions.NetworkListen, "the address it binds")]
[Untrusted]
public sealed class ServeMcp(ServeMcpParameters parameters) : ASource
```

A source that binds a loopback `HttpListener` and speaks the small, stateless part of MCP:

| Request | Answer |
|---|---|
| `initialize` | the protocol version, the `tools` capability, the server's name and version |
| `notifications/initialized` | `202`, no body |
| `ping` | `{}` |
| `tools/list` | the tools from the `tools=` file |
| `tools/call` | emit an `McpCall` with a lease, wait for the pipeline's `Send`, write the JSON-RPC result |
| anything else | `-32601` |

MCP's current revision is `2026-07-28`, whose Streamable HTTP is stateless by default: capabilities travel with each request and there is no handshake to keep. Many clients still send `initialize`, so the server answers it and ignores `notifications/initialized`. The C# SDK's v2.0 implementation is the reference for the shapes; the plugin doesn't take the SDK because it can't assume ASP.NET Core is in `meep run`'s shared framework. `HttpListener` is in the runtime, and the subset above is a few hundred lines.

`tools=` takes a path to a JSON file, or `json:` with the text inline. The schema is passed through verbatim; validate only that it's an object and the names are unique and well formed. Relative paths currently follow the working folder rather than the pipeline's, so v1 should require an absolute path or a path under `root=` until that is fixed (Q647).

```json
[
  {
    "name": "lights.on",
    "title": "Turn the lights on",
    "description": "Turns on the lights in one room.",
    "inputSchema": {
      "type": "object",
      "properties": { "room": { "type": "string" } },
      "required": ["room"]
    },
    "annotations": { "readOnlyHint": false, "destructiveHint": false }
  }
]
```

The call message:

```csharp
/// <summary>A tool call an MCP client made, waiting for the pipeline's answer.</summary>
public sealed record McpCall(string Name, string Arguments, string CallId)
    : Message, IHasDynamicMembers
{
    /// <summary>Reads an argument by name, so an expression can write msg.room.</summary>
    public bool TryGetMember(string name, out object? value) => ...;
}
```

`msg.Name` is the tool, and `msg.room` is the argument. `Arguments` stays as raw JSON for logging and for `Send`. A tool name is the pipeline's own; there is no magic in it.

### The reply

This is the core change the plugin needed, and it is now built. Add to `Meep2.SDK.Messages`:

```csharp
/// <summary>
/// A lease a Send with no address can reply through. A module that serves a protocol Meep doesn't know —
/// MCP, gRPC, a chat webhook — emits each request with a lease that implements this, and the pipeline
/// answers with the ordinary Send.
/// </summary>
public interface IReplyLease
{
    /// <summary>
    /// Writes a reply. <paramref name="text"/> is what Send's text= evaluated to, or null when Send
    /// should reply with the message itself. <paramref name="status"/> is 200 unless Send's status= says
    /// otherwise, and 500 for an error unless error-status= does. <paramref name="contentType"/> is what
    /// content-type= says, or null when the lease should use the message's own. The lease owns the
    /// protocol envelope and the mapping from a status to its error shape.
    /// </summary>
    Task ReplyAsync(Message message, string? text, int status, string? contentType,
        CancellationToken cancellationToken);
}
```

`SendReply` matches it before `IConnectionLease` and passes the evaluated text, status and content type:

```csharp
case IReplyLease reply:
    await reply.ReplyAsync(message, text, status, contentType, cancellationToken).ConfigureAwait(false);
    break;
```

`Serve.MCP` derives `McpCallLease : Lease, IReplyLease`. It writes the JSON-RPC envelope, maps `status >= 400` to `isError: true`, and in `OnFinishedAsync` writes a `-32000 "the pipeline didn't answer"` if nothing replied. A second reply after the request has been answered throws, and `Send` reports it as an error rather than letting it escape.

This is the smallest generic hook that removes the wall. It is not MCP-specific: a gRPC server, a Matrix bot or a queue consumer in a plugin can use the same interface, and `Send` is the one reply verb everyone already knows.

### Safety

- Bind loopback only unless `listen=` says otherwise, and refuse plain `http://` off-loopback, as `NuGetFeeds` does.
- Validate `Host` and `Origin` to stop DNS rebinding; default to no browser origins. A local server that answers any `Origin` is a browser's way into the pipeline.
- `token="meep.mcp"` names a vault secret. If the address isn't loopback, a token and TLS are required.
- `max-in-flight` returns 429 rather than letting a queue grow. Each call has a `timeout=` and a lease, so a dropped message becomes a JSON-RPC error, not a hung client.
- Calls are messages in pipeline order. A slow tool holds the ones behind it; that is Meep's contract, and `Distribute` or a second pipeline is the way to more concurrency. Don't add a parallel-dispatch mode that breaks the one-message-at-a-time rule.
- `[Untrusted]` means a tool argument can't choose a file path or an endpoint with the pipeline's permissions. If the tool needs a path, the pipeline writes it, or a `Verify` vouches for the argument.

Example:

```
#plugin nuget:Meep.Agents 0.1.0

Serve.MCP "http://127.0.0.1:7301/mcp/" tools="/home/you/meep/tools/lights.json" token="meep.mcp"
    Where msg.Name == "lights.on"
        Send text="turned on {msg.room}"
    Where msg.Name == "today"
        Fetch "https://api.example.com/today"
            Send text="{msg.Text}" content-type="application/json"
```

The first branch replies immediately through the lease. The second fetches and then replies with the response. Nothing in the arguments can choose the `Fetch` endpoint; it is written in the pipeline.

## The two MCP servers

### Server A: `meep-mcp`, the control plane

A standalone dotnet tool, stdio by default, with an optional loopback or HTTPS HTTP mode. It talks to the daemon through `Meep2.Client`, the public client library phase 1 extracts, so it can list and control pipelines without being one.

| Tool | Daemon route | Gate |
|---|---|---|
| `meep_status` | `GET /` | — |
| `meep_pipelines` | `GET /pipelines` | observe |
| `meep_pipeline` | `GET /pipelines/{name}` | observe |
| `meep_graph` | `GET /pipelines/{name}/graph` | observe |
| `meep_stats` | `GET /pipelines/{name}/stats` | observe |
| `meep_source` | `GET /pipelines/{name}/source` | observe |
| `meep_tap` | `GET /pipelines/{name}/modules/{module}/tap` | observe + content |
| `meep_inject` | `POST /pipelines/{name}/modules/{module}/inject` | inject |
| `meep_start` | `POST /pipelines` | control |
| `meep_stop` | `DELETE /pipelines/{name}` | control |
| `meep_reload` | `POST /pipelines/{name}/reload` | control |
| `meep_state` | `GET /pipelines/{name}/state` | state |

Defaults matter more than the list:

- `--allow=observe` is the default. `inject`, `control`, `state` and `content` are opt-in. A model with `control` can stop the pipeline that waters the plants; make that a deliberate choice.
- `--pipeline=<name>` restricts every tool to one pipeline.
- `--root=<folder>` restricts `meep_start` to pipeline files under a folder.
- Tool annotations (`readOnlyHint`, `destructiveHint`, `idempotentHint`) are set honestly, so a client can ask before the destructive ones.
- `meep_tap` is off unless `content` is allowed. The security review's I3 is right that taps carry `Authorization`, cookies and `Meep-Credential` headers; a control server that exposes taps by default leaks more than it explains.
- The server's `instructions` field tells the client the basics: Meep runs pipelines, `meep_tap` shows what one is doing, and changing a pipeline needs `control`.

For Claude Desktop and IDE clients, stdio is the right transport: the client launches `meep-mcp`, the OS user is the authentication, and nothing is on the network. For ChatGPT connectors, the server needs a public HTTPS endpoint; run the HTTP mode behind a tunnel or on a small VPS, require a bearer token in v1, and plan OAuth 2.1 (the MCP SDK has authentication hooks) before sharing it with anyone else.

### Server B: `meep-mcp pipelines`, the gateway

The gateway connects as an MCP client to each pipeline's `Serve.MCP` endpoint, lists its tools, namespaces them (`home.lights.on`, `newsletter.draft`), and re-exposes them through one MCP server. It can run as stdio for Claude Desktop or HTTP for a remote client.

Configuration is a short list, because discovery isn't in core yet:

```json
{
  "servers": [
    { "name": "home", "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" },
    { "name": "newsletter", "url": "http://127.0.0.1:7302/mcp/", "token": "meep.mcp" }
  ]
}
```

This satisfies "actions and queries defined and provided by pipelines" without a daemon registry. The next step is for `Serve.MCP` to register its address and tool list with the daemon (a `POST /mcp` route or a `meep://@mcp` announcement), so the gateway asks the daemon instead of being configured (Q636).

## Settings

Three layers, with a hard line between them:

| Layer | Where | Contains | Shared? |
|---|---|---|---|
| Pipeline | the `.meep` file | which connection, prompt, limits | yes: committed, recorded, tapped |
| Machine settings | `~/.meep/settings/Meep.Agents.json` | connections, endpoints, models, MCP servers, budgets | private to the machine |
| Secrets | `~/.meep/secrets/` | the API keys themselves | never leaves the vault |

That separation is the security property. A pipeline can be shared, recorded or tapped without exposing a key, and the settings file can be read without decrypting anything. A settings file is `0600` in `PrivateFolders`' sense, and it holds names, never values.

```json
{
  "default": "deepseek",
  "connections": {
    "deepseek": {
      "format": "openai",
      "baseUrl": "https://api.deepseek.com",
      "path": "/chat/completions",
      "model": "deepseek-flash",
      "secret": "deepseek",
      "auth": "bearer",
      "timeout": "5m",
      "maxTokens": 4096
    },
    "claude": {
      "format": "anthropic",
      "baseUrl": "https://api.anthropic.com",
      "model": "claude-sonnet-4-5",
      "secret": "claude-key",
      "version": "2026-10-21"
    },
    "ollama": {
      "format": "openai",
      "baseUrl": "http://127.0.0.1:11434/v1",
      "model": "llama3.2",
      "auth": "none"
    }
  },
  "mcp": {
    "servers": {
      "meep": { "command": "meep-mcp", "args": ["--allow", "observe"] },
      "home": { "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" }
    }
  },
  "limits": {
    "maxCallsPerMinute": 60,
    "budgetPerDay": "5.00"
  }
}
```

Precedence is line parameter, then connection profile, then settings defaults, then the model catalogue. `baseUrl` must be `https://` except on loopback, and `path` is joined to it without double slashes. `auth` is a small enum: `bearer`, `x-api-key`, `api-key`, `basic`, or `none`. `headers` is a map for gateways that need one, and a header value may be `secret:name` so a gateway key is also a vault secret.

`env:` references are allowed for CI (`"secret": "env:ANTHROPIC_API_KEY"`), but vault names are the default. Don't read provider environment variables silently: a pipeline that looks like it uses the vault but actually reads the environment is harder to reason about, and `meep-agents doctor` can't check it.

Proposed setup UX:

```bash
meep-agents connect deepseek
# Endpoint [https://api.deepseek.com]:
# Model [deepseek-flash]:
# API key: ********
# Stored as "deepseek" in the macOS Keychain.
# Allow which pipelines? [*]: newsletter
# Wrote ~/.meep/settings/Meep.Agents.json.
# Test? [Y/n]: deepseek-flash replied in 1.2s (18 in, 42 out).

meep-agents connect claude
meep-agents connect custom --format openai --base-url https://gateway.example.com/v1 --model my-model
meep-agents status
meep-agents doctor
meep-agents mcp install claude
```

`meep-agents mcp install claude` prints the JSON for Claude Desktop's config and offers `--write`; it does not edit another application's config without asking. For ChatGPT, it prints the HTTPS instructions, since the connector is configured in the web UI.

The optional core addition is a generic `meep plugins settings <name>` that validates against a schema the plugin ships and opens the file in `$EDITOR`. That gives every plugin a settings surface and lets `meep lsp` show a bad setting before the pipeline runs, but it isn't required for this plugin to work: `Meep.Agents.Core` can read and validate the same file itself (Q638).

## Secrets

This belongs in Meep, not the plugin. Every plugin that talks to a service needs one, the ToDo's feed tokens (Q624) need one, and a plugin that ships its own vault would fragment the trust story.

### Layout and keys

```
~/.meep/secrets/
  vault.json           metadata, wrapped master key, encrypted values
  vault.json.bak       the previous version, for a torn write
  vault.lock           an exclusive lock while writing
```

`vault.json` holds no plaintext values. A random 32-byte master key (MK) encrypts each secret with AES-256-GCM, under a per-secret key derived with HKDF-SHA256 (`info = "meep-secret:" + name + ":" + version`) and AAD covering the name, version and vault ID. A separate HMAC over the canonical metadata — the allow-list, provider and timestamps — stops someone who can write the file from quietly widening a secret's audience. Write atomically: a temporary file, fsync, rename, and keep the previous version.

MK is wrapped by one or more wrappers, so a vault can open on a desktop and in CI:

| Platform | Default | Stronger option |
|---|---|---|
| macOS | Keychain item, `kSecAttrAccessibleWhenUnlockedThisDeviceOnly`, `kSecAttrSynchronizable=false` | a P-256 Secure Enclave key wrapping MK via ECIES, with optional user presence |
| Windows | DPAPI `CurrentUser` | a CNG key in the Platform Crypto Provider (TPM), non-exportable |
| Linux desktop | Secret Service (`org.freedesktop.secrets`) | TPM 2.0 through `systemd-creds` or tpm2-tss |
| Linux system daemon | `systemd-creds` (TPM plus host key) | — |
| Headless / CI | a passphrase-derived KEK (PBKDF2-SHA256, 600k iterations in v1; Argon2id through Konscious if the dependency is acceptable) | a `0600` master-key file, opt-in with a loud warning |

**Secure enclaves:** an enclave cannot store arbitrary API keys or run the vault logic. It can hold the wrapping key that unlocks the vault, which is exactly what the SEP and TPM are good at, and what macOS already does for Keychain items. That protects the vault at rest against another user, backups and a stolen disk. It does not protect against malware running as the user, a compromised Meep process, or a trusted plugin asking for what it is allowed to read. Say that in the docs rather than implying more.

**macOS caveat:** Keychain ACLs are tied to the binary's code signature, so an unsigned development `meep` may prompt on every rebuild or fail. Prototype that before committing to Keychain as the default; the passphrase wrapper is the fallback. The Secure Enclave wrapper has the same signing question, which is why it is opt-in after the Keychain path works.

### API and CLI

For plugins, in `Meep2.SDK.Secrets`:

```csharp
public abstract class SecretLease : IDisposable
{
    public abstract ReadOnlyMemory<byte> Bytes { get; }
    public string? Text { get; }              // decoded on first use
    public abstract void Dispose();           // zeroes what it can
}

public interface ISecretStore
{
    ValueTask<SecretLease> GetAsync(string name, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken); // metadata only
}
```

On `ModuleContext`:

```csharp
public virtual ISecretStore Secrets => throw new NotSupportedException(...);
public virtual string MeepFolder => ...;   // MEEP_HOME or ~/.meep
```

The plugin never sees a vault path or a wrapper. The host unlocks once, caches MK in memory, and zeroes it on lock or exit.

```bash
meep secrets init
meep secrets set deepseek                 # prompt with echo off; never take the value as an argument
meep secrets set deepseek --stdin         # CI
meep secrets list
meep secrets allow deepseek --pipeline newsletter
meep secrets remove deepseek
meep secrets rotate                       # new MK, re-encrypt every secret
meep secrets lock
meep secrets doctor                       # permissions, wrapper availability, torn files
```

Never accept the value as an argument: it lands in shell history and `ps`. Read from `/dev/tty` with echo off, or from stdin. Omit `get`/`export` by default; if they exist, require a TTY and print a warning.

### Permission and allow-list

Add to `MeepPermissions`:

```csharp
public const string SecretsRead = "meep.secrets.read";   // scoped by secret name
public const string SecretsWrite = "meep.secrets.write"; // for verbs that store refreshed tokens
```

The vault's allow-list is the effective gate. It is checked with the pipeline's name and the plugin's name. Default to ask-on-first-use in an interactive `meep run`, and refuse with the command to run in the daemon. A fresh secret is not silently available to every pipeline, and the user does not have to predict every pipeline name at `set` time.

Whether `SecretsRead` goes in `MeepPermissions.ForPipelines` is a policy choice. Putting it there keeps `#holds=none` meaningful and lets `context.Holds` work; the allow-list remains the control. Without it, a pipeline that uses `Prompt` needs a `#permission` line that the runtime can't grant by itself, which is a worse first experience.

## What Meep must add

| Addition | Why | Rough size |
|---|---|---|
| `IReplyLease` in `Meep2.SDK.Messages` | `Send` can answer MCP and any future plugin protocol | 1 day (**built**) |
| `Meep2.Secrets` + SDK interfaces + `meep secrets` + permission | Native vault; also answers Q624's feed tokens and could later hold the authority key (Q304) | 2–3 weeks |
| `Meep2.Client` (extract `DaemonClient`, `DaemonConnection`, contracts) | `meep-mcp` and any other client without referencing the server | 2–3 days |
| `context.MeepFolder`, `context.Settings` | Plugins stop guessing paths; generic settings validation in `meep lsp` | 3–5 days |
| `context.Network` safe HTTP helper | One place for endpoint checks, DNS pinning and `Reach` handling; otherwise every plugin can miss rebinding | ~1 week |
| Daemon MCP tool registry (`POST /mcp`, `GET /mcp`) | Lets `meep-mcp pipelines` discover tools instead of a static list | ~1 week, later |
| `GET /verbs` on the daemon | Lets the control server help write pipelines | ~2 days, optional |

The first three are on the critical path. The plugin can be written against `Meep2.SDK` plus a temporary direct read of the settings file while the settings API lands.

## Dependencies

| Dependency | Used by | Licence | Why |
|---|---|---|---|
| `ModelContextProtocol` | `meep-mcp` stdio, gateway, tests | MIT | official C# SDK, v2.0 implements 2026-07-28; targets net8–net10, consumable from net11 |
| `ModelContextProtocol.Core` | gateway client, tests | MIT | minimal client and low-level server |
| `ModelContextProtocol.AspNetCore` | `meep-mcp --http` only | MIT | Streamable HTTP; not in the plugin, not in `meep run` |
| `Konscious.Security.Cryptography.Argon2` | `Meep2.Secrets` passphrase wrapper, optional | MIT | Argon2id; PBKDF2 needs nothing |
| `System.Security.Cryptography.ProtectedData` | `Meep2.Secrets` on Windows | MIT | DPAPI |
| `Tmds.DBus.Protocol` | `Meep2.Secrets` on Linux | MIT | Secret Service; or P/Invoke libsecret |
| `Microsoft.Extensions.Hosting` | `meep-mcp` | MIT | hosting for the stdio server |

No provider SDKs, no `Microsoft.Extensions.AI`, no JSON Schema library in v1. The plugin can be BCL-only apart from the MCP client if the tool loop lands in a later phase.

## Phases

1. **Core prerequisites** (1–2 weeks). `IReplyLease`, then `Meep2.Client`, then the secrets store with macOS Keychain and passphrase first, Windows and Linux wrappers after. The secrets store is the long pole; start it first after the reply lease.
2. **`Prompt`, single-turn** (1–2 weeks). OpenAI-compatible and Anthropic adapters, SSE, errors, `[Untrusted]`, tests against recorded SSE fixtures. DeepSeek and Claude are the acceptance tests.
3. **Settings and setup** (1 week). The JSON file, `meep-agents connect/status/doctor`, secret references, the model catalogue.
4. **`Serve.MCP`** (1–2 weeks). `HttpListener`, the JSON-RPC subset, `McpCallLease`, the tools file, conformance tests with the official MCP client.
5. **`meep-mcp` control plane** (1 week). Daemon tools, `--allow` gating, stdio packaging, the Claude Desktop snippet.
6. **Gateway and tool loop** (2 weeks). `meep-mcp pipelines`, namespacing, `Prompt tools=` with MCP client calls, conversation state.
7. **Polish.** Signing, NuGet packaging, docs, a Pi test with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, and a security pass on redaction and tap exposure.

## What was built

Phase 1, first change:

- `src/Meep2.SDK/Messages/IReplyLease.cs` — the public contract, with the text/status/content-type meanings and the "the lease owns the envelope" rule.
- `src/Meep2.Modules/Send.cs` — `SendReply` finds and calls `IReplyLease` as well as its own internal leases.
- `tests/Meep2.Tests/ReplyLeaseTests.cs` — a pipeline answers a request through a fake lease; an error becomes a 500; a lease that has already answered reports it without throwing. Three tests, and the existing lease and hosting tests still pass.
- `docs/writing-verbs.md` — the Leases section now says how a plugin's request gets answered.
- `docs/writing-plugins.md` — "How a plugin runs" points at the same hook.

The rest of phase 1 is not built yet: `Meep2.Secrets`, `meep secrets`, and `Meep2.Client`.

## Things found while building

- **`Send`'s lease filter was a closed set.** `message.Leases.Where(lease => lease is HttpRequestLease or IConnectionLease)` is the wall in one line: a plugin's lease travels with the message but is invisible to the reply verb. The fix is a public interface, not a special case for MCP.
- **`IReplyLease` needs the `text == null` case.** `Send` without `text` means "reply with the message itself", and an HTTP lease streams a body; a plugin lease has to decide what its protocol does with the message's text or body. Documenting that is cheaper than another parameter.
- **The error path still calls `context.Answered`.** A reply to an error is still a reply, so a plugin lease gets the same `error-reply` and `error-status` treatment as an HTTP request. That is what makes `Send error-status=403` work under `Serve.MCP` without a second verb.
- **Relative paths are a live trap.** `Serve.MCP tools="tools.json"` would follow the working folder today. The design uses absolute paths until the loader is fixed, or `root=` if that lands first.

## Questions

**Q625. The shape: a plugin, a shared core, a setup CLI and one MCP tool with two modes.** I'd keep `Meep.Agents` as the only assembly Meep scans, `Meep.Agents.Core` for the provider and settings code both the plugin and the tools use, `meep-agents` for setup, and `meep-mcp` for both servers (a `pipelines` subcommand for the gateway). The alternative is one package that does everything, which makes the plugin carry the daemon client and the MCP server's ASP.NET Core dependency into every pipeline host.

**Answer (11 December 2026):** Approved as recommended.

**Q626. `Prompt` is the verb's name, and `connection=` names a profile rather than an endpoint.** `Prompt` is already the name in [ideas.md](ideas.md); `connection` is the smallest word that says "a named endpoint and key" without saying "API key" in a pipeline. The alternative, `Model` or `Ask`, collides with the person-in-the-loop `Ask` idea, and `Api` says too little.

**Answer:** Approved.

**Q627. Two wire formats, no provider SDKs.** `openai` covers DeepSeek, OpenAI, Azure, OpenRouter, Groq, Together, Mistral, Ollama, LM Studio and vLLM; `anthropic` covers Claude. Add `/v1/responses` and Gemini later. This is the smallest set that meets the request and covers the local models a Pi can reach over the LAN.

**Answer:** Approved.

**Q628. Streaming is the transport; `deltas` is the message choice.** `stream=true` is always used, because waiting for a whole answer is slower and more likely to hit a timeout, but `deltas=false` by default so a pipeline sees one `ModelReply` per prompt. `deltas=true` emits `ModelDelta` children for a UI or a progress branch. The alternative, always emitting deltas, makes every downstream module handle both shapes.

**Answer:** Approved.

**Q629. One `ModelReply`, with `Text`, `Model`, `Provider`, `FinishReason` and `Usage`.** A type per provider would leak the wire format into pipelines. `IHasText` makes `{msg}` and `Send text="{msg}"` work. `Usage` carries tokens, with cached input named, so a budget can be a `Where` rather than a plugin feature.

**Answer:** Approved.

**Q630. Conversations live in `context.State`, as text.** `conversation=` and `keep-turns` store alternating role and text entries, capped by turns and an approximate token budget. Storing messages would keep every ancestor of every turn alive, which the guide warns against. The alternative, no history at all, makes a chat pipeline impossible.

**Answer:** Approved.

**Q631. `Prompt` handles one message at a time.** Meep's contract is one message at a time, in order, so a module can keep state in its fields without locking. A model call is slow, and that is what buffers, `Distribute` and several pipelines are for. A `concurrent=` parameter would break the contract and the leak-free module model for a latency win that the runtime can already give.

**Answer:** Approved.

**Q632. `Serve.MCP` uses `HttpListener`, not ASP.NET Core.** `PluginLoadContext` shares only the host's `TRUSTED_PLATFORM_ASSEMBLIES`; `meep run` doesn't load `Microsoft.AspNetCore.App`, so a Kestrel-based plugin would fail there. `HttpListener` is in the shared runtime and is enough for loopback. Remote TLS is a reverse proxy's job in v1, or an opt-in Kestrel mode later.

**Answer:** Approved.

**Q633. The reply is a public `IReplyLease` in the SDK, and `Send` calls it.** This is the one change that makes `Serve.MCP` a Meep pipeline rather than a protocol server with its own reply verb. It is also generic: a gRPC or Matrix plugin gets it for free. The alternative, a `McpReply` verb, would make every protocol teach pipeline authors a new verb.

**Answer:** Approved; built.

**Q634. Pipeline tools are declared in a JSON file with the MCP tool shape, and calls arrive as `McpCall`.** The file is the same shape the MCP client expects, so there is no translation to explain. `msg.Name` routes, and `msg.room` reads an argument because `McpCall` implements `IHasDynamicMembers`. The alternative, tools declared inline in Meeplang, would need a new syntax and a schema language inside the pipeline.

**Answer:** Approved.

**Q635. `meep-mcp` is standalone, stdio first, read-only by default.** It talks to the daemon through `Meep2.Client`, so it works when no pipeline is running. `--allow=observe` is the default; `inject`, `control`, `state` and `content` are explicit. The alternative, a pipeline that hosts the control server, can't start the pipeline it is meant to control.

**Answer:** Approved, and kept separate from `meep`. A Pi is a sensor or actuator platform, so the MCP SDK and the control tools stay off its engine binary; `meep-mcp` is installed on the hub. That is also why it uses `Meep2.Client`, not `Meep2.Daemon`.

**Q636. The gateway starts with a static list; discovery comes later.** `meep-mcp pipelines` reads a list of `Serve.MCP` URLs and namespaces their tools. A daemon tool registry (`POST /mcp`, `GET /mcp`) is the right next step, but it is a separate core change and the static list proves the gateway without it.

**Answer:** Approved.

**Q637. Settings are one JSON file per plugin, with three layers and secrets by name.** `~/.meep/settings/Meep.Agents.json` holds connections, endpoints and MCP servers; the pipeline holds the connection name and prompt; the vault holds values. `env:` is allowed explicitly, not silently. The alternative, settings in the pipeline file, would put endpoints and model names in every pipeline and make a shared pipeline machine-specific.

**Answer:** Approved.

**Q638. The settings API in core is optional; the plugin can read its own file first.** `context.Settings` and `meep plugins settings` are the right generic home, but they are not on the critical path. `Meep.Agents.Core` can read and validate `~/.meep/settings/Meep.Agents.json` itself, and switch to `context.Settings` when it lands. The cost is a duplicated path rule and no `meep lsp` validation until then.

**Answer:** Approved as recommended; build the core API when it is cheap.

**Q639. The secret store is core, `Meep2.Secrets`, with `meep secrets`.** A plugin-owned vault would fragment the trust story, and the feed tokens in Q624 need the same store. The store's CLI and SDK are generic; the plugin only names secrets. The alternative, a `Meep.Agents` vault, would be faster to ship and wrong to reuse.

**Answer:** Approved.

**Q640. `meep.secrets.read`, with the vault's allow-list as the gate.** Add `SecretsRead` to `MeepPermissions` and to `ForPipelines`, so `#holds=none` narrows it and `context.Holds` works, and let the allow-list decide which pipeline may read which secret. Ask on first use in an interactive run; refuse with the command in the daemon. The alternative, no permission and only the allow-list, makes the verb catalogue and `@trust` blind to the secret.

**Answer:** Approved.

**Q641. macOS defaults to a Keychain item; the Secure Enclave is opt-in.** A Keychain item already uses the SEP on Apple silicon, and it is the path with the fewest signing surprises. A P-256 SEP key wrapping MK via ECIES is stronger and worth having, but only after a one-day spike proves it works from an unsigned development binary. The passphrase wrapper is the fallback in both cases.

**Answer:** Approved.

**Q642. MCP `2026-07-28`, with the official C# SDK where it fits.** `meep-mcp` uses `ModelContextProtocol` v2.0; `Serve.MCP` hand-rolls the stateless subset over `HttpListener` because the plugin can't assume ASP.NET Core. The version is a moving target, so check the SDK's implemented revision before each release and keep `initialize` for older clients.

**Answer:** Approved.

**Q643. Stdio for Claude and IDEs; HTTPS plus a tunnel for ChatGPT; OAuth later.** The OS user is the authentication on stdio, which is the strongest and simplest story. A remote connector needs a public HTTPS endpoint, a bearer token in v1, and OAuth 2.1 before it is shared. The alternative, binding HTTP to `0.0.0.0` with a token, is a weekend that becomes an incident.

**Answer:** Approved.

**Q644. Phase order: reply lease, secrets, client, `Prompt`, `Serve.MCP`, control server, gateway.** The reply lease is a day and unblocks the server; the secrets store is the long pole and should start next; `Meep2.Client` unblocks the control server; `Prompt` can be built in parallel once the settings shape is fixed. The alternative, building the plugin against a temporary key file and retrofitting the vault, would put secrets in pipelines during development and make the retrofit harder.

**Answer:** Approved.

**Q645. Three packages, versioned together, with the plugin signed.** `Meep.Agents` (NuGet or folder), `meep-agents` and `meep-mcp` share a version so a bug report names one number. The plugin is signed with `meep sign`; the tools are ordinary .NET tools. The alternative, one package, drags the daemon client and ASP.NET Core into every plugin host.

**Answer:** Approved.

**Q646. Test the wire, not the network.** Recorded SSE fixtures for each provider, a fake `HttpMessageHandler`, golden request bodies, redaction tests, and the official MCP client against `Serve.MCP`. Add a Pi test with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and a real DeepSeek/Claude call behind an environment variable. The alternative, live provider tests on every run, is slow, flaky and bills the user.

**Answer:** Approved.

**Q647. Relative paths need fixing before `Serve.MCP` ships.** Today they follow the working folder, not the pipeline's, so `tools="tools.json"` is ambiguous. V1 uses an absolute path or `root=`; the loader fix is the better long-term answer. This is a known Meep bug, not an Agents one.

**Answer:** Use absolute paths in v1; fix the loader separately.

**Q648. Prompts are recorded; secrets are not.** A `Record` of a pipeline that calls a model writes the prompt text, as it writes any message. That is consistent with Meep, but the docs should say it plainly, and `Record` could grow a `redact=` option later. Secrets never enter messages, so they can't be recorded; model output can contain anything, so a recording of an answer is as sensitive as the answer.

**Answer:** Document it; consider `redact=` later.

**Q649. The control server is the dangerous surface, so the defaults are conservative.** `observe` is the default; `tap` is `content`, not `observe`; `start` is `root`-limited; `stop` and `inject` are opt-in. A model with `control` can stop a pipeline, and an LLM client may be persuaded to. The alternative, all tools on by default, is a demo that becomes a liability.

**Answer:** Approved.

**Q650. The next step is the secrets store, not the plugin.** `Meep2.Secrets` with a macOS Keychain wrapper and a passphrase wrapper, the vault format, `meep secrets init/set/list/allow/remove/rotate/lock/doctor`, `ISecretStore` and `context.Secrets`, and the `meep.secrets.read` permission. `Prompt` can't be written honestly until it can name a secret instead of taking a key. `Meep2.Client` follows, and `Prompt` starts once the store opens.

**Answer:** Approved; started. The vault core, `meep secrets`, the macOS Keychain wrapper and `context.Secrets` are built; `Meep2.Client`, `Prompt` and `Serve.MCP` are built; `meep-mcp` is next.

## Built after Q650

`Meep2.Client` now holds `DaemonClient`, `DaemonConnection`, the API's contracts and the WebSocket client. `meep`, the daemon and the tests use it through a global using; it references `Meep2.SDK`, `Meep2.Shared` and `Meep2.Security`, and not the daemon, runtime, Raft or Git, so a tool can control pipelines without carrying a server. The client tests and the subscription tests pass, including binary CBOR frames.

`Prompt` is in the sibling `MeepAgent` repository's `Meep.Agents` project, with `Meep.Agents.Core` for the settings and the two wire formats. It reads `settings/Meep.Agents.json` through `context.MeepFolder`, names a secret in the vault, checks the endpoint, streams OpenAI-compatible or Anthropic SSE, and emits `ModelReply`, `ModelDelta` when `deltas=true`, and errors that say which secret to replace. The end-to-end test runs Meeplang through the plugin registry, a fake OpenAI endpoint, the vault and a `Sink`, and asserts the answer and its usage.

`Serve.MCP` is built in the same plugin. It binds a loopback `HttpListener`, reads its tools from an absolute file or `root=`-relative file, speaks `initialize` and the 2026-07-28 `server/discover` probe, lists the tools, and turns `tools/call` into an `McpCall` answered by the ordinary `Send` through `IReplyLease`. It refuses a foreign `Host` or any `Origin`, can require a vault bearer token, caps calls in flight and request size, and returns JSON-RPC errors for an unanswered call. The tests include the official `ModelContextProtocol.Core` client, successful and error-status calls, a call nothing answers, a bad origin and a vault token. It is HTTP on loopback only in v1; TLS and remote clients are a proxy's job.

`meep-mcp` is built at `src/Meep2.Mcp`: a standalone stdio tool on `Meep2.Client` and the official `ModelContextProtocol` SDK. Its tools are `meep_status`, `meep_pipelines`, `meep_pipeline`, `meep_graph`, `meep_stats`, `meep_source`, `meep_tap`, `meep_inject`, `meep_start`, `meep_stop`, `meep_reload` and `meep_state`; observe is the default and the rest are `--allow` flags. It filters by `--pipeline`, restricts `meep_start` by `--root`, and hides disallowed tools. The tests drive a real daemon and run a real stdio client against the built tool. Its `pipelines` mode is the static gateway: it reads a server list, connects to each `Serve.MCP` endpoint over the official client, namespaces the tools (`home.lights.on`), preserves their schemas, and serves them over stdio. Reading bearer tokens from the vault and rejecting non-loopback `http://` endpoints are built; daemon discovery and the gateway's HTTP mode are not. The tool loop is still to come.

## Fixed after review, 13 December 2026

A review of what was built found these, now fixed on the `secrets-fixes` branches of Meep2 and MeepAgent:

- **`Prompt` refused messages from outside.** A class-level `[RequiresPermission(meep.network.send)]` is a gate, which `@trust` and `[Untrusted]` narrow, so `Prompt` refused anything made from Listen, Fetch.HTTP or Serve.MCP. The gate is gone; the endpoint check, written in full, was already enough (Q372). A test with `@trust=none` above `Prompt` fails with the gate and passes without it.
- **A pipeline could choose the key.** `Prompt`'s `secret=` took any vault name or any `env:` variable, `MEEP_VAULT_PASSPHRASE` included, and sent it to the connection's endpoint. `secret=` is removed, as Q637 meant: only the connection in the settings names its key. `env:` still works there, for CI, but not for a `MEEP_` variable.
- **`meep.secrets.read` was never checked.** Modules now read a secret through `context.ReadSecretAsync(name, message, writtenInFull, …)`, which demands it, scoped by the secret's name, before the allow-list, so `#holds=none` and `@trust` narrow it as Q640 meant. `context.Secrets` is no longer public.
- **A secret that couldn't be read restarted the module.** The vault's own exceptions escaped `HandleAsync`. The allow-list's refusal is now a `PermissionDeniedException`, and a missing secret, no vault, or a locked or damaged vault is the SDK's `SecretUnavailableException`, which the runtime emits as an error without a restart or counting it towards stopping the branch. `Prompt` also reports an answer that isn't JSON, or a connection that breaks off part-way, as an error rather than a fault.
- **The daemon never saw changes to the vault.** A store read `vault.json` once. It now looks at the file before each read and reads it again if another process changed it, opening the wrapper again if the master key was rotated, and checking the metadata MAC before believing it. Each write takes the lock, reads the file again under it and changes that, so two processes writing at once keep both changes.
- **The master key was held once per pipeline and never zeroed.** The daemon made a provider for each pipeline and never disposed them. It now opens one for all its pipelines and disposes it when it stops. HKDF and the Keychain's `CFDataCreate` no longer copy keys into arrays that aren't zeroed, and reads, writes and `LockAsync` take one gate, so locking never zeroes a key in use.

Still open from the same review: the allow-list names pipelines and plugins by names anyone can claim, rather than by credential or signer; ask-on-first-use (Q640) isn't built; a Linux daemon can only take the passphrase from its environment; `meep run` asks for it in the middle of the pipeline; `Serve.MCP`'s token is optional, against Q653; gateway discovery accepts any `https://` address and token name a module announces; and `meep_start` isn't limited to a root without `--root`.

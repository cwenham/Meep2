# Meep.Agents

`Prompt` sends a message's text to a model and emits its answer as a `ModelReply`. The provider, model and key stay in machine settings and the vault, never in a pipeline.

```
#plugin nuget:Meep.Agents 0.1.0

Listen "https://0.0.0.0:8080/ask/"
    Prompt "Answer this briefly: {msg.Text}" connection="deepseek"
        Send text="{msg}"
```

## Settings

`~/.meep/settings/Meep.Agents.json` names connections. A connection is an OpenAI-compatible endpoint (`format: "openai"`) or Anthropic's Messages API (`format: "anthropic"`).

```json
{
  "default": "deepseek",
  "connections": {
    "deepseek": {
      "format": "openai",
      "baseUrl": "https://api.deepseek.com",
      "model": "deepseek-flash",
      "secret": "deepseek"
    },
    "claude": {
      "format": "anthropic",
      "baseUrl": "https://api.anthropic.com",
      "model": "claude-sonnet-4-5",
      "secret": "claude-key"
    },
    "ollama": {
      "format": "openai",
      "baseUrl": "http://127.0.0.1:11434/v1",
      "model": "llama3.2",
      "auth": "none"
    }
  }
}
```

The key is a secret in the vault, named by `secret`. `auth` is `bearer` (the OpenAI default), `x-api-key` (the Anthropic default), `api-key` (Azure) or `none`. `secret` may be `env:NAME` for CI. Endpoints must be `https://`, except `http://` on loopback. `headers` adds a gateway's headers, and a value of `secret:name` comes from the vault.

```bash
meep secrets init                 # once
meep secrets set deepseek         # asks with echo off
meep secrets allow deepseek --pipeline newsletter
```

## Parameters

| Parameter | Default | What it does |
|---|---|---|
| `prompt` | required, positional | What to ask, as a template: `"{msg.Text}"`. |
| `connection` | `default` | A named connection; never an endpoint. |
| `model` | the connection's | Overrides the model. |
| `system` | none | A system prompt, as a template. |
| `max-tokens` | the provider's | The answer's limit. |
| `temperature` | the provider's | 0 to 2. |
| `timeout` | `2m` | The whole answer. |
| `first-token-timeout` | `30s` | How long before the model must say something. |
| `deltas` | `false` | Emit a `ModelDelta` for each piece as well as the `ModelReply`. |
| `secret` | the connection's | Overrides the secret's name, or `env:NAME`. |

`ModelReply` has `Text`, `Model`, `Provider`, `FinishReason` and `Usage` (`Input`, `Output`, `CachedInput`). It implements `IHasText`, so `{msg}` and `Send text="{msg}"` work. The prompt and the answer are `[Untrusted]`: a model can't choose a file or an endpoint with the pipeline's permissions just because it read a web page.

`ModelToolCall` is defined for the tool loop that comes next; `Prompt` doesn't emit it yet.

## Limits

- One message at a time, in pipeline order, as every Meep module is. Use `Distribute` or several pipelines for concurrency.
- The secret lease stays open while the answer streams, because the request's headers hold the key. Don't reuse a lease or put `lease.Text` in a field.
- Prompt text and answers in a `Record` are recorded. A secret is not, because it never enters a message.
- No tool loop yet: `tools=` and `max-steps=` are not implemented. `Serve.MCP` follows.

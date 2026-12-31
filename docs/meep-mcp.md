# meep-mcp

`meep-mcp` is the control-plane MCP server: it lets a model or an IDE see what Meep is running and, if it's allowed, change it. It speaks MCP over stdio, so Claude Desktop or an IDE launches it, and it talks to the daemon through `Meep2.Client`, not through the `meep` command.

It also has a `pipelines` mode: a gateway that aggregates the tools exposed by pipelines' `Serve.MCP` endpoints into one MCP server. The gateway is described below.

It is a separate dotnet tool, not part of `meep`. A Pi that runs a sensor pipeline doesn't carry the MCP SDK or a control server.

## Build and install

```bash
dotnet build src/Meep2.Mcp
dotnet run --project src/Meep2.Mcp -- --help

# or as a local tool
dotnet pack src/Meep2.Mcp -c Release
dotnet tool install --global --add-source src/Meep2.Mcp/bin/Release Meep2.Mcp
```

For Claude Desktop, add a server it launches:

```json
{
  "mcpServers": {
    "meep": {
      "command": "meep-mcp",
      "args": ["--allow=observe"]
    }
  }
}
```

## Options

```
meep-mcp [--allow=LIST] [--pipeline=NAME] [--root=FOLDER]
```

| Option | Default | What it does |
|---|---|---|
| `--allow=LIST` | `observe` | What the tools may do, comma or space separated: `observe`, `inject`, `control`, `state`, `content`. |
| `--pipeline=NAME` | all | Restricts every tool to one pipeline. |
| `--root=FOLDER` | none | The absolute folder `meep_start` may start pipeline files from. Without it, `meep_start` isn't offered. |
| `--help`, `-h` | | Prints help. |
| `--version` | | Prints the version. |

`--allow=observe` is read-only. `control` starts (with `--root`), stops and reloads pipelines; `inject` puts a message into a module; `state` reads saved state; `content` allows `meep_tap`. A model with `control` can stop the pipeline that waters the plants, so that is deliberately opt-in.

`--pipeline` filters the list and status, refuses another pipeline's detail, graph, source, state, tap, injection and stop, and refuses to start a file whose name isn't that pipeline. `--root` is checked before the daemon is asked, so a model can't start an arbitrary file. Without `--root`, `meep_start` isn't offered at all, and the server says so on stderr; addresses (`https://`, `git+https://`) are never started (Q649, Q680).

## Tools

| Tool | Permission | What it does |
|---|---|---|
| `meep_status` | observe | The daemon's version, process, socket, permissions and pipelines. |
| `meep_pipelines` | observe | The pipelines running, with their state and whether their files are watched. |
| `meep_pipeline` | observe | One pipeline's modules and their counts. |
| `meep_graph` | observe | One pipeline's modules, parameters, spans and links. |
| `meep_stats` | observe | One pipeline's counts now. |
| `meep_source` | observe | The Meeplang text a running pipeline was loaded from. |
| `meep_tap` | observe + content | Samples messages passing a module for a few seconds. |
| `meep_inject` | inject | Puts a text or JSON message into a module. |
| `meep_start` | control | Starts a pipeline from a file under `--root`. |
| `meep_stop` | control | Stops a pipeline, letting messages finish. |
| `meep_reload` | control | Reloads a pipeline from its file. |
| `meep_state` | state | Reads a pipeline's saved state, optionally with entries. |

A tool that isn't allowed isn't listed at all. The annotations are honest: observing tools are read-only, `meep_stop` is destructive, and `meep_start` is control rather than read-only. The server's `instructions` tell the client that Meep runs pipelines and that changing one needs control.

`meep_tap` takes `pipeline`, `module`, an optional `limit` (10), `seconds` (5), `where` expression and `sample` fraction. It returns an array of `{ dropped, withheld, message }` objects. A tap carries request headers and message content, which is why it is opt-in.

`meep_tap` and `meep_state` never ask for what's in messages marked `delicate` or above ([How sensitive a message is](verbs.md#how-sensitive-a-message-is-sensitivity)), whatever `--allow` says, since what a model reads goes to whoever runs it. The model sees such a message's type, ID, times and level, with `"hidden": true`. If `where` would have needed to look inside one, the array has a `{ notice }` that says so.

## The pipeline gateway

`meep-mcp pipelines` connects to each pipeline's `Serve.MCP` endpoint and re-exposes its tools under a namespaced name such as `home.lights.on`. Use it when a model should act through the tools a pipeline defines, rather than only through the control plane.

```bash
# Discover the running pipelines from the daemon.
meep-mcp pipelines

# Or name the servers in a file.
meep-mcp pipelines --servers=$HOME/.meep/gateway.json
```

For Claude Desktop, add a second server beside the control plane:

```json
{
  "mcpServers": {
    "meep-pipelines": {
      "command": "meep-mcp",
      "args": ["pipelines"]
    }
  }
}
```

Discovery reads the daemon's `GET /mcp` list. A pipeline appears there when its module calls `context.Listening(address, new ListeningService("mcp", token))`; `Serve.MCP` does that when it binds. The entry carries the pipeline name, the bound loopback address and the vault secret's name, never the token's value. The runtime lists a token's name only if that module read the secret itself, so a pipeline can't have the gateway send it another's token, and the gateway keeps only `http://` loopback addresses from discovery, saying on stderr which it left out (Q679). The gateway namespaces that pipeline's tools by its name, folding anything other than letters, digits, `-` and `_` to `-`.

The daemon can be reached through the environment described below. Discovery needs the gateway on the same machine as the daemon, because `Serve.MCP` binds loopback there; it refuses a daemon reached over `https://`. For a remote daemon, use a static file and an address the gateway can reach, or run the gateway there.

`--servers` can also come from `MEEP_MCP_SERVERS`. A static file is still useful when the gateway should see only some pipelines, or when the addresses aren't discoverable:

```json
{
  "servers": [
    { "name": "home", "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" },
    { "name": "newsletter", "url": "http://127.0.0.1:7302/mcp/", "token": "meep.mcp" }
  ]
}
```

`name` is the namespace; it may contain letters, digits, hyphens and underscores. `url` must be `https://`, or `http://` on loopback, which is never reached through a proxy. `token` is a vault secret name, not a value. The gateway reads it with the `plugin:meep-mcp` identity; allow the secret to that plugin, not `*`, when you can. The token is sent as `Authorization: Bearer`. On a machine with no terminal for a passphrase, give it as a systemd credential called `meep-vault-passphrase`, a file named by `MEEP_VAULT_PASSPHRASE_FILE` that only you can read, or `MEEP_VAULT_PASSPHRASE`; a Keychain vault needs nothing.

The gateway connects once at startup, lists each server's tools, copies their input and output schemas and annotations, and serves the combined tool list over stdio or Streamable HTTP. A tool call is forwarded unchanged to the owning pipeline; the pipeline's own `Serve.MCP` permission gates and Meep gates still decide what happens. The gateway does not grant control by itself. All it adds is [where the client is](#where-a-client-is), when that's another machine.

Server names and namespaced tool names must be unique. A malformed config, a discovery result the gateway can't use, a non-loopback `http://` endpoint, an unreachable server, or a tool-name collision stops the gateway with a message on stderr; stdout belongs to MCP. The gateway never reads a token value from the config file.

### HTTP mode

```bash
meep-mcp pipelines --http --http-token=meep.gateway
```

This serves Streamable HTTP at `http://127.0.0.1:7300/mcp/` by default, or at `--http=http://127.0.0.1:PORT/PATH`. `--http-token` names a vault secret; HTTP clients must send it as `Authorization: Bearer`. HTTP mode refuses a request whose `Host` isn't the bound address, and refuses any browser `Origin`. It binds loopback only: for a remote client, put a TLS reverse proxy or tunnel in front and forward requests to the loopback address. Have the proxy preserve the bound `Host`, because that header is part of the DNS-rebinding check, and say [where the client is](#where-a-client-is). For nginx:

```nginx
location /mcp/ {
    proxy_pass http://127.0.0.1:7300;
    proxy_set_header Host 127.0.0.1:7300;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header Forwarded "";
}
```

HTTP mode needs the ASP.NET Core shared framework, which comes with the .NET SDK and the ASP.NET Core runtime. Stdio mode does not start it.

### Where a client is

How sensitive an answer may be depends on where it goes: a `compromising` one may go to a program on this machine, but to another machine only over an encrypted connection and with [`@clear`](verbs.md#leaving-the-pipeline-clear). The pipeline decides, but every call it gets comes from the gateway, on this machine. So the gateway tells it, on each call, what the proxy said of that call's client:

| The client | What the pipeline is told | What it takes the client to be |
|---|---|---|
| Launched the gateway, over stdio | nothing | on this machine |
| Called the HTTP address from this machine | nothing | on this machine |
| Came through a proxy that says so in its headers | its `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, `X-Real-IP` and `Via`, whichever it sent, word for word | on another machine, over an encrypted connection only if `Forwarded` or `X-Forwarded-Proto` says `https` at every hop, and both do if both are there |

- **Have the proxy add `X-Forwarded-For` and `X-Forwarded-Proto`.** nginx doesn't unless you tell it to, as above. Caddy does it itself. If a proxy adds no header at all, a client on another machine looks like one on this machine, and could be sent a `compromising` answer without `@clear`.
- **Have the proxy remove a `Forwarded` header that a client sent,** as the empty one above does in nginx. Otherwise a client could use it to say that its connection is encrypted when it isn't.
- **An SSH tunnel adds no headers,** and nor does running the gateway over SSH (`ssh pi meep-mcp pipelines`). For a pipeline used that way, write `@clear=delicate` on the `Send` that answers, which refuses anything from `compromising` up wherever the client is.
- **For a pipeline on another machine,** behind a proxy of its own, that proxy may replace these headers with its own. The pipeline still knows that the client is elsewhere, but `https` then means only that the gateway's own connection is encrypted. So let clients reach the gateway's proxy only by `https`.
- **A `grave` answer never goes to any client,** here or elsewhere, whatever a proxy says of the connection. But a tool's arguments have been through the proxy and the gateway before the pipeline can mark them, so don't have anything `grave` sent in that way.
- **The list of tools** is asked for once, as the gateway starts, and shown to every client. So in HTTP mode it's asked for as for a client that could be anywhere (`Forwarded: for=unknown`). `Serve.MCP` won't give such a client a tools file that `meep mark` has as `compromising` or above, and then the gateway stops and says which pipeline refused. Move the file to where it isn't marked, or use stdio.

## How it connects

It reads the same environment as `meep`:

- `MEEP_DAEMON`: an `https://` daemon address, or unset for the local socket.
- `MEEP_CREDENTIAL` and `MEEP_IDENTITY`: the credential and key to sign requests with.
- `MEEP_CLIENT_CERTIFICATE` and `MEEP_CLIENT_KEY`: a client certificate for mutual TLS.
- `MEEP_DAEMON_CA`: the authority to trust the daemon's certificate by.

Without `MEEP_DAEMON`, it uses `$MEEP_HOME/daemon/meep.sock`, with `~/.meep` as the default Meep folder. Stdout belongs to MCP; diagnostics and startup errors go to stderr.

## Limits

- The control-plane server is stdio only. The gateway has stdio and loopback HTTP; a remote HTTP client needs TLS, a bearer token and, before sharing, OAuth.
- Discovery lists the running pipelines the daemon sees and their loopback addresses. A remote daemon's loopback `Serve.MCP` isn't reachable from another machine without a tunnel or a static address the gateway can reach.
- The daemon remains the authority. A remote credential may be refused by the daemon even when `meep-mcp` was started with `--allow=control`.
- `meep_stats` returns the current detail, not a live stream. `meep_tap` samples for its short window and then stops; it is not a long-lived subscription.
- Tools run one daemon request at a time per call; the daemon's own concurrency rules still apply.

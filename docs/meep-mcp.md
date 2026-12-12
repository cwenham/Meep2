# meep-mcp

`meep-mcp` is the control-plane MCP server: it lets a model or an IDE see what Meep is running and, if it's allowed, change it. It speaks MCP over stdio, so Claude Desktop or an IDE launches it, and it talks to the daemon through `Meep2.Client`, not through the `meep` command.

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
| `--root=FOLDER` | anywhere | Restricts `meep_start` to pipeline files under an absolute folder. |
| `--help`, `-h` | | Prints help. |
| `--version` | | Prints the version. |

`--allow=observe` is read-only. `control` starts, stops and reloads pipelines; `inject` puts a message into a module; `state` reads saved state; `content` allows `meep_tap`. A model with `control` can stop the pipeline that waters the plants, so that is deliberately opt-in.

`--pipeline` filters the list and status, refuses another pipeline's detail, graph, source, state, tap, injection and stop, and refuses to start a file whose name isn't that pipeline. `--root` is checked before the daemon is asked, so a model can't start an arbitrary file.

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

`meep_tap` takes `pipeline`, `module`, an optional `limit` (10), `seconds` (5), `where` expression and `sample` fraction. It returns an array of `{ dropped, message }` objects. A tap carries request headers and message content, which is why it is opt-in.

## How it connects

It reads the same environment as `meep`:

- `MEEP_DAEMON`: an `https://` daemon address, or unset for the local socket.
- `MEEP_CREDENTIAL` and `MEEP_IDENTITY`: the credential and key to sign requests with.
- `MEEP_CLIENT_CERTIFICATE` and `MEEP_CLIENT_KEY`: a client certificate for mutual TLS.
- `MEEP_DAEMON_CA`: the authority to trust the daemon's certificate by.

Without `MEEP_DAEMON`, it uses `$MEEP_HOME/daemon/meep.sock`, with `~/.meep` as the default Meep folder. Stdout belongs to MCP; diagnostics and startup errors go to stderr.

## Limits

- Stdio only in this version. HTTP mode for remote clients is not built yet; a remote `meep-mcp` needs TLS, a bearer token and OAuth before it should be shared.
- The daemon remains the authority. A remote credential may be refused by the daemon even when `meep-mcp` was started with `--allow=control`.
- `meep_stats` returns the current detail, not a live stream. `meep_tap` samples for its short window and then stops; it is not a long-lived subscription.
- Tools run one daemon request at a time per call; the daemon's own concurrency rules still apply.

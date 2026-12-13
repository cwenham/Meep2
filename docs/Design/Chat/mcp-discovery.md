# MCP discovery and the gateway's HTTP mode

Written 13 December 2026, after the `meep-mcp pipelines` gateway and `Serve.MCP` were built. This records the two
changes that make the gateway usable without a static list and by a remote MCP client. Questions continue the
numbering in [agents.md](agents.md).

## Discovery

A pipeline's module already tells the daemon where it is bound with `context.Listening(address)`. The gateway needed
the same announcement to say that the address speaks MCP, and which vault secret gates it. The change extends that
generic call rather than adding an MCP-specific registration API:

```csharp
context.Listening(address.AbsoluteUri, new ListeningService("mcp", tokenName));
```

`ListeningService` carries a protocol name and a secret's **name**, never its value. The runtime keeps it with the
module's `ListeningAt`, the daemon carries it through `ListenInfo.Protocol` and `ListenInfo.Token`, and `GET /mcp`
returns the running entries. `Serve.MCP` calls it when its `HttpListener` starts and clears it when it stops.

**Q651. Announce through `context.Listening`, not a `POST /mcp` registration.** A plugin cannot easily call the
daemon's API from inside a daemon-hosted pipeline, and adding a second registration path would duplicate the
permission and lifecycle rules that `Listening` already has. The daemon can see a module that has stopped, so
discovery entries disappear with the pipeline, without a stale registry. The alternative, a separate registry with
`POST` and expiry, would need a new credential path and a cleanup job before it was as accurate.

**Q652. The registry carries addresses and token names; the gateway lists tools itself.** The endpoint is the
authority on its tool schemas, annotations and availability. Storing a copy in the daemon would go stale as soon as
a pipeline reloads, and it would make the daemon a tool-schema proxy. A gateway that connects still has to handle an
unreachable endpoint, so listing is not extra work. The entry is enough for discovery: pipeline name, loopback
address, and the vault secret's name.

Discovery deliberately excludes plain HTTP `Listen`s: a module that does not name a protocol is not an MCP server.
Pipelines are namespaced by their name, with characters outside letters, digits, `-` and `_` folded to `-`. A
collision is an error rather than a silent second server with the same tool names.

## HTTP mode

`meep-mcp pipelines --http --http-token=NAME` serves the same aggregated tools over Streamable HTTP instead of
stdio. The default is `http://127.0.0.1:7300/mcp/`. It binds loopback only; TLS and remote exposure belong to a
reverse proxy or tunnel.

HTTP mode uses `ModelContextProtocol.AspNetCore` and its stateless Streamable HTTP transport. The alternative, a
hand-written `HttpListener` adapter around the SDK's transport, would save the ASP.NET Core framework reference but
would reproduce request parsing, SSE responses, session rules and error mapping that the official integration
already maintains. The gateway runs on a hub, not a Pi, so the framework is worth it.

**Q653. HTTP clients must present a vault secret.** `--http-token` is required; there is no unauthenticated HTTP
mode. The middleware checks a constant-time bearer match, rejects a foreign `Host` and any browser `Origin`, and
returns 404 outside the MCP path. Stdio remains the OS-user-authenticated path Claude Desktop and IDEs use. The
alternative, loopback as authentication, would let any local process call a pipeline's tools without even naming a
credential.

A gateway that discovers endpoints from a remote daemon still has the address problem: `Serve.MCP` binds a loopback
address on the daemon's machine. Discovery is therefore for a gateway on that machine; elsewhere a static file can
name a reachable address, or the gateway can run there.

## What this does not do

- It does not put tool schemas in the daemon.
- It does not make `Serve.MCP` remotely reachable, or terminate TLS.
- It does not refresh a running gateway when pipelines start or stop; the list is taken at startup.
- It does not add OAuth; a shared HTTP gateway needs it before it is exposed beyond a trusted operator.

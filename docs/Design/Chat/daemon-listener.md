# What a daemon's TLS listener is

Written 24 December 2026. Prompt 10 in `~/Projects/Synesthesia/docs/Design/meep2-prompts.md`: Synesthesia sets a host up over SSH, then trusts whatever TLS certificate the daemon first shows it, because nothing over SSH says which certificate is the right one. On the branch `daemon-listener`, made from `main` at 2497ba4. What a client needs to know is in [clients.md](../../clients.md#another-machine) and [synesthesia-handover.md](../synesthesia-handover.md#a-daemons-tls-listener-24-december-2026).

## The command

`meep daemon listener` says it in words, and with `--json`:

```json
{
  "id": "ad1edeb3-ed21-44a0-a240-33f1803bc512",
  "from": "daemon",
  "listen": "https://0.0.0.0:7380",
  "addresses": ["https://studio.example.com:7380", "https://strawberry:7380", "https://192.168.1.31:7380"],
  "names": ["studio.example.com"],
  "clientCertificate": "none",
  "certificate": "-----BEGIN CERTIFICATE-----\n…",
  "chain": ["-----BEGIN CERTIFICATE-----\n…"],
  "fingerprint": "E2FC18092B50A014…",
  "expires": "2027-01-23T19:11:23+00:00"
}
```

- **It asks the running daemon**, by a new route, `GET /listener`, so the certificate is the one it's serving. A certificate file renewed since the daemon started isn't.
- **With no daemon running, it reads the settings file**, and `from` is `settings`. It does the same for a running daemon from before the route. `--config <file>` reads that file without asking.
- **Addresses** are the `meep-names`, then what `listen` is bound to: for `0.0.0.0` or `[::]`, the machine's names and addresses. Which of them reach the daemon depends on the client's network.
- **Never the key**, only certificates.

## Found on the way: a certificate's chain wasn't sent

The daemon loaded only the first certificate in its file, so it sent that one alone, even when the file had the rest of the chain. A client that trusted only the root refused it. `meep` itself had the matching fault: with `MEEP_DAEMON_CA`, it ignored the certificates sent with the daemon's own. Both are fixed; `openssl s_client` now verifies such a daemon by its root alone. Listens had the same fault, and now send the whole chain too (Q861).

## `meep trust issue` taking 12 seconds

It doesn't now, and nothing in Meep seems to have caused it. On strawberry (Pi 4), from a self-contained linux-arm64 build:

| Build | `trust list`, cold | `trust issue`, cold | `trust issue`, warm |
|---|---|---|---|
| fa6b467, which the prompt was written against | 1.4 s | 2.0 s | 1.4 s |
| 2497ba4 | 1.4 s | 2.1 s | 1.5 s |

"Cold" is with the program's files out of the disk cache. `ssh-keygen` itself takes 13 ms; the rest is .NET starting and compiling. I'd guess the 12 s was the first run after copying the build over, while the SD card was still busy writing it, but I didn't reproduce that. Meep is left as it is.

## Questions

**Q860.** Who may ask `GET /listener`?

**As built:** a client that holds `meep.daemon.observe`. Everything in it but `meep-names` and the other addresses is shown to anyone who opens a TLS connection.

**Answer:** As built.

**Q861.** An https:// or wss:// `Listen` has the same fault as the daemon had: it sends only the first certificate in its file. With a certificate from a private authority that has one in between, clients that trust only the root refuse it. Should Listens send the whole chain too? I'd say yes; it's a small change to what the certificate pool keeps.

**As built:** not changed, since it's outside what was asked.

**Answer:** Yes.

**Built.** An https:// or wss:// `Listen` sends every certificate in its file, PEM or PKCS#12, and so does a meep:// one with a port and certificate of its own. The certificate pool keeps the others beside the Listen's own. A test connects to both kinds with a client that knows only the root; before the change it was refused with `PartialChain`.
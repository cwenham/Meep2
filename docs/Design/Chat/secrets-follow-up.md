# Secrets and MCP: what the review left open

Written 13 December 2026, on the branch `secrets-open-items`, after the fixes in [agents.md](agents.md#fixed-after-review-13-december-2026). Questions are numbered from Q674, after [gather.md](gather.md)'s. Built first, to the recommendations, as the user asked for the work to start; each question says what was built, so an answer that differs is a change to make.

## What was left open

1. The allow-list names pipelines and plugins by names anyone can claim.
2. Ask-on-first-use (Q640) isn't built.
3. `meep run` asks for the vault's passphrase in the middle of the pipeline.
4. A Linux daemon can only take the passphrase from its environment.
5. `Serve.MCP`'s token is optional.
6. Gateway discovery accepts any address and token name a module announces.
7. `meep_start` isn't limited to a folder unless `--root` is given (against Q649).

## 1. Who the allow-list names

A secret's allow-list held `*`, `pipeline:<name>` and `plugin:<name>`, and a read matched if any entry named the pipeline or the plugin asking. Both names are the asker's own say-so. A pipeline's name is whatever started it chose; a plugin's is its assembly's name, which its author chooses.

Since the review's fixes, a read also needs `meep.secrets.read`, which a pipeline nobody vouches for doesn't hold. That leaves the pipelines that do hold it, and they aren't all the owner's: a pipeline signed by a key in `allowed_signers`, and one started by a daemon client, hold it too. Any of them could call itself `newsletter` and read what `pipeline:newsletter` was meant to give the owner's own file.

So an entry now names who vouches, as well as a name:

| Entry | Matches |
|---|---|
| `*` | anyone holding `meep.secrets.read` for the secret |
| `pipeline:newsletter` | a pipeline called `newsletter` that the owner vouches for: their own file, or text they gave `meep run` or the daemon themselves |
| `pipeline:newsletter@SHA256:…` | a pipeline called `newsletter` signed by that key, or started by a daemon client with that key |
| `signer:SHA256:…` | any pipeline that key signed or started, whatever it's called |
| `plugin:Meep.Agents` | the plugin of that name, signed by a key in `allowed_signers` |
| `plugin:Meep.Agents@SHA256:…` | the plugin of that name, signed by that key |

A signed pipeline is named by its signer even when a client started it: the signer vouches for what it does, and the client only chose to run it. A plugin that developer mode let in unsigned, or that its line trusts only by a pinned SHA-256, matches no `plugin:` entry; allow its pipelines instead. A plugin can already do anything the process can, so this isn't a wall against a hostile one, but it stops a second plugin taking the first one's name to read its keys.

`meep secrets allow deepseek --pipeline newsletter` writes the owner's form. `--by alice` (a name in `allowed_signers`) or `--by SHA256:…` writes the signed form; `--signer alice` writes `signer:`. `meep secrets list` shows a key by its name in `allowed_signers` where it has one. A refusal says which command would allow exactly what asked, `--by` included.

The entries are in the metadata the vault's MAC covers, so they can't be widened by editing the file. Entries already written as `pipeline:<name>` now mean the owner's pipeline of that name, which is what they were written for.

**Q674. Name who vouches, as well as the name.** As in the table: a plain `pipeline:` entry is the owner's pipeline of that name, `@` pins a key, `signer:` allows everything one key vouches for, and `plugin:` needs a trusted signature. The alternatives: keep names alone and rely on `meep.secrets.read`, which leaves a signed or client-started pipeline free to take a name; or allow by key only, with no names, which makes the owner's own pipelines (which have no key) all-or-nothing. *Built as described. Recommendation: as built.*

**Answer:** As built.

## 2. Asking on first use

Q640 said to ask in an interactive `meep run` and refuse, with the command, in the daemon. The daemon already refused with the command. Now `meep run`, when standard input and standard error are both a terminal, asks when the allow-list refuses a read:

```
newsletter (your own file) asks for the secret "deepseek", for Prompt #2 from Meep.Agents.
Allow it? [y] this run, [a] always, [N] no:
```

`y` allows that pipeline that secret until `meep run` ends. `a` adds the entry the refusal would have suggested to the vault, the owner's form or the `@` form, and reads it. Anything else refuses, as before, and isn't asked again in the same run. Only one question is open at a time; a second module asking waits for the first answer. A module waiting for an answer waits only for its own message; the rest of the pipeline goes on, so its output can appear around the question.

Nothing is asked when `meep run` reads its pipeline from standard input, has no terminal, or when the read is refused by `meep.secrets.read` rather than by the allow-list: `#holds` and `@trust` are the pipeline's own word, not a question for the person.

**Q675. Ask on the terminal, with this run and always.** As described. The alternative, asking only at `meep secrets set` time, is what made the person predict every pipeline's name. A third choice, "never for this pipeline", would need a deny list in the vault; refusing is the default, so it isn't needed yet. *Built as described. Recommendation: as built.*

**Answer:** As built.

## 3. Unlocking before the pipeline starts

`meep run` opened the vault when the first module read a secret, so the passphrase prompt came in the middle of the pipeline's output, and a source that read its token as it started raced the prompt.

Now, once a pipeline is built and before it starts, `meep run` opens the vault if any of its modules' verbs declares `meep.secrets.read`, with `[ChecksPermission]` or `[RequiresPermission]`, and a vault exists. Opening a Keychain vault asks nothing, or shows macOS's own dialog; a passphrase vault asks on the terminal, three times at most, as `sudo` does. If it still can't be opened, `meep run` says why and goes on: a pipeline may use secrets on only some of its branches, and each read then fails with that reason. A verb that reads a secret without declaring it still gets the old prompt, the first time it reads.

**Q676. Open the vault before starting, when a verb says it reads secrets.** As described. The alternatives: always open it when a vault exists, which asks for a passphrase for pipelines that never read a secret; or a flag (`meep run --unlock`), which the person has to know about. *Built as described. Recommendation: as built.*

**Answer:** As built, but failing to open the vault should mean that pipeline fails to run at all. If a branch depends on a secret, we assume there's a good reason for it.

*Built to the answer, in `meep run` and the daemon alike.* Before a pipeline starts, if any of its verbs declares `meep.secrets.read` and there's a vault, the host opens it: `meep run` asks three times on a terminal, and the daemon tries once. If it can't be opened, the pipeline isn't started, with an error such as "newsletter wasn't started: Prompt #2 reads secrets, and the vault couldn't be opened: That passphrase doesn't open the vault.", and `meep run` exits with 1. Its restart policy doesn't start it again, since what it lacked won't come of waiting; starting it again, with `meep start`, tries again, and a failure is no longer remembered between pipelines. With no vault at all, the pipeline still starts: nothing could be opened, and a verb such as `Serve.MCP` with `token="none"`, or a model needing no key, reads nothing. A verb that reads a secret without declaring it still opens the vault at its first read.

## 4. The passphrase for a Linux daemon

A Linux daemon had no Keychain, so a passphrase vault needed `MEEP_VAULT_PASSPHRASE` in its environment, where `systemctl show`, `/proc/<pid>/environ` and crash reports can see it, and the unit file holds it in plain text.

The daemon, `meep run`, `meep secrets` and the `meep-mcp` gateway now look in order for:

1. `$CREDENTIALS_DIRECTORY/meep-vault-passphrase`, a systemd credential a system service loads with `LoadCredentialEncrypted=`. systemd keeps it encrypted at rest by the machine's TPM or host key (or both), and decrypts it into memory only the service's user can read, while the service runs.
2. `MEEP_VAULT_PASSPHRASE_CREDENTIAL`, a file sealed with `systemd-creds --user encrypt`, which Meep opens with `systemd-creds --user decrypt`: the way for a user service (below).
3. `MEEP_VAULT_PASSPHRASE_FILE`, a file that must be the user's alone to read and to change, as a pipeline file must be to earn the owner's credential.
4. `MEEP_VAULT_PASSPHRASE`, as before.

`meep daemon install` on Linux does the setup: if the daemon's vault uses a passphrase, it asks for it (or finds it as above), checks that it opens the vault, and seals it with `systemd-creds encrypt` into `daemon/vault-passphrase.cred`. A system service's unit gets `LoadCredentialEncrypted=`; a user service's gets `MEEP_VAULT_PASSPHRASE_CREDENTIAL=` naming the file. Without `systemd-creds`, it says so and gives the other ways. Secret Service, for a desktop's keyring, is left for later.

**Found on the Pi:** a user's service manager can't load an encrypted credential. On strawberry (Debian 13, systemd 257), a user unit with `LoadCredentialEncrypted=` fails at the credentials step with "Failed to determine local credential key: Permission denied", since the user manager tries to read the root-only host key itself; others have reported the same. `systemd-creds --user decrypt`, run by the service, works, through systemd's own decryption service, which checks the caller's user. So a user service names the sealed file instead. The system service's `LoadCredentialEncrypted=` is systemd's documented way, but wasn't tried on a Pi, as it needs root. (`systemd-creds` made the machine's host key, `/var/lib/systemd/credential.secret`, the first time it was used there.)

**Q677. systemd credentials first, then a file, then the environment; `meep daemon install` sets the first up.** As described. The alternatives: a wrapper that keeps the master key itself in `systemd-creds`, which is stronger (no passphrase at all) but makes a vault that opens only under that service; or Secret Service, which needs a desktop session that a Pi daemon doesn't have. *Built as described. Recommendation: as built, with a `systemd-creds` wrapper later if a vault is only ever used by the daemon.*

**Answer:** As built.

## 5. `Serve.MCP`'s token

`Serve.MCP` required a bearer token only if `token=` named one. Q653's reason for requiring one on the gateway applies here too: loopback isn't authentication, and any process on the machine, or a browser page that gets past the Origin check, could call a pipeline's tools.

`token=` is now required. `token="none"` serves with no token, on purpose, and the loader warns that anything on this machine can call the tools. (It's quoted because a bare `none` reads as a constant's name.)

**Q678. Require `token=`, with `token="none"` to say so.** As described. The alternative, a token by default that `meep secrets` makes on first use, is friendlier but means a pipeline writes to the vault, which needs `meep.secrets.write` and an answer to who may read the token it made. *Built as described, in MeepAgent. Recommendation: as built.*

**Answer:** As built.

## 6. What discovery believes

`Serve.MCP` announces its address and its token's name through `context.Listening`, and the gateway reads that token from the vault as `plugin:meep-mcp` and sends it to the address. Nothing checked either. A pipeline could bind its own listener and announce another pipeline's token name, or an `https://` address anywhere, and the gateway would send it the token.

Now:

- **The runtime keeps a token name only if that module has read the secret.** `context.Listening(address, service)` with a token the module hasn't read through `ReadSecretAsync` is kept without its service, so it isn't discovered, and the pipeline gets a notice saying why. A module can then only have the gateway send it a token it could read already.
- **The gateway accepts only `http://` loopback addresses from discovery,** since `Serve.MCP` binds nothing else, and refuses discovery from a daemon on another machine, whose loopback isn't the gateway's. A static servers file can still name an `https://` endpoint elsewhere.

**Q679. Tokens the announcer has read, and loopback addresses only.** As described. The alternative, reading the token as the announcing pipeline, so the allow-list decides, needs the gateway to know who vouches for that pipeline (Q674), which the daemon's `/mcp` list doesn't carry. *Built as described. Recommendation: as built.*

**Answer:** As built.

## 7. `meep_start` without a root

Q649's answer was that `start` is root-limited, but `meep-mcp --allow=control` without `--root` let `meep_start` start any absolute path, and any signed or pinned pipeline from a URL.

Now `meep_start` is offered only when `--root` is given. With `--allow=control` and no `--root`, the server says on standard error that `meep_start` is left out and why, and offers `meep_stop` and `meep_reload` as before. URLs stay refused, as they were with a root.

**Q680. No root, no `meep_start`.** As described. The alternative, a default root such as `~/.meep/pipelines`, is a folder nothing else in Meep uses yet. *Built as described. Recommendation: as built.*

**Answer:** As built.

## Things found while building

- **A bare `none` is a constant's name in Meeplang,** so `Serve.MCP … token=none` failed to load with "There's no constant called none". It's written `token="none"`.
- **A plugin's assembly name was all the allow-list had to go on.** The plugin's signer was checked when it was installed and then dropped. Its load context now keeps the signer's fingerprint (`IPluginOrigin`), and the runtime reads it from the module's type, so nothing has to carry it through the registry.
- **A pipeline's verbs aren't known as types until its modules are made,** which is after it starts. `BuiltPipeline.AnyModuleDeclares` looks the verbs up in the registry the pipeline was built with instead, so `meep run` can open the vault before anything runs.
- **A refusal said which pipeline, but not which command would allow it, once who vouches mattered.** It now gives the exact `meep secrets allow … --by SHA256:…`, and `meep run` names the signer or client in its question.
- **MeepAgent built only against a Meep2 checkout beside it.** It now takes `-p:Meep2Root=` for a worktree, and turns off SourceLink's Git queries itself, which fail on its SHA-256 repository.

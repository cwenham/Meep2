# Handover: `Changed` over the library's certificate books

Written 19 December 2026, from the session building [library-expansion.md](library-expansion.md) on the branch `library-expansion`. The user asked for this to be done in a separate session and worktree.

## What's wanted

Two uses of `Changed` that came out of the library design (Q723):

1. **A machine's roots changed.** Report when the set of root certificates a machine trusts changes: a root added (by an OS update, a person, or malware), removed, or newly revoked. A root nobody expected is worth knowing about.
2. **Fleet drift.** Show which machines in a fleet (the test Pis: strawberry, huckleberry, cranberry, cloudberry, lingonberry, blackberry) trust a different set of roots, or are behind on revocations, than the others.

Both are security audits, in the spirit of the Common Passwords book. The roots are **never** used to vouch for Meep peers.

## Where things stand

- **`Changed` isn't built.** Its design is in `docs/Design/Chat/changed.md` on the branch `worktree-changed-since` (commit 945e6bb, a worktree at `.claude/worktrees/changed-since`): `Watch existing=changed` and a verb `Changed <value> by <key>` that passes a message when the value for its key differs from the last that went through, remembered in the pipeline's state. Its questions **Q692–Q706 are unanswered**. Build nothing of `Changed` until the user has answered them.
- **The certificate books are being built** on `library-expansion`, in the main checkout. When done they'll be:
  - **Root Certificates**: the machine's roots from .NET's `X509Store(StoreName.Root, LocalMachine)`, as items deriving from `BookItem` with the certificate's `Subject`, `Issuer`, `NotBefore`, `NotAfter`, `SerialNumber`, `Thumbprint` (SHA-256), DER, and `Revoked`/`RevokedBy` once Q749 is answered. Read through the `LibraryPool`, so an OS update shows within minutes.
  - Perhaps **CA Certificates** (intermediates) and **Revoked Certificates**, if the user agrees to Q749–Q751.
  - `Save … format=pem` for writing certificates as PEM.
- Until `library-expansion` is merged into `main`, this work has no Root Certificates book. Ask the user before merging `refs/heads/library-expansion` into this branch; never push it.

## Suggested order

1. Bring Q692–Q706 from `changed.md` to the user, with the recommendations already written there, and record their answers in that file, as the project's design documents do (`**Answer:**` lines, then an "After your answers" section).
2. Build `Changed` (and `Watch existing=changed`) as answered, with tests in `tests/Meep2.Tests`, docs in `docs/verbs.md`, and `docs/codemap.md` kept current.
3. Once Root Certificates is available, add the two uses, probably as cookbook recipes or examples in `docs/verbs.md`:
   - roots changed: `Interval 1h` → `Enumerate "Root Certificates" all=true` → `Changed` keyed by thumbprint, plus a way to notice a root that's *gone*, which per-key change detection alone doesn't see (a question for the user if `changed.md` doesn't settle it);
   - fleet drift: each daemon's roots gathered over `meep://` (see `docs/Design/Chat/state-management/` for meep:// and `Batch by fam.X`, Q666–Q673) and compared. Test it on the Pis; there's a standing OK to test builds there over SSH.
4. New design questions continue from the next free number. The library session uses Q714–Q732 and Q749–Q756, `interval-calendar.md` uses Q733–Q746 and this session Q747–Q748, so start at **Q757**, and check `grep -rhoE "^[0-9]{3}\. " docs/Design/Chat | sort -n | tail -1` across branches before numbering.

## Project rules to follow

- Read `CLAUDE.md` and `docs/codemap.md` first. Design decisions are numbered questions in `docs/Design/Chat/`; code comments cite them.
- Unset `MEEP_DAEMON`, `MEEP_CREDENTIAL` and `MEEP_IDENTITY` when running tests. The .NET 11 SDK is in `~/.dotnet`: set `PATH` and `DOTNET_ROOT` before `dotnet`.
- Breaking changes are fine before the first tagged release.
- Commit, merge and push only when the user asks.

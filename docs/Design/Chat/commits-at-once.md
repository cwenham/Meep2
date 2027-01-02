# Commits to pending at the same moment

Written 1 January 2027, on the branch `pending-commits-in-turn` from `main` at abd06d6.

## The problem

An edit to a running pipeline in a Git repository is committed to `pending` (Q32). Meep found the branch's tip, built and signed a commit on it, which takes `ssh-keygen` a while, and then moved the branch. Nothing held the branch meanwhile. When two pipelines in one repository were edited together, both commits could be built on the same tip, and the second to finish moved the branch off the first. Its client had been told it was saved, and it wasn't on the branch. Other edits failed with Git's own errors, such as "failed to lock file".

The same happened to a commit you made on `pending` with `git` while Meep was signing one of its own.

## As built

- **One at a time in each repository.** `RepositoryTurn` in `src/Meep2.Git` gives each commit a turn, from finding the tip to moving the branch. Working trees added with `git worktree` share their repository's turns, since they share its branches. Other repositories don't wait.
- **The branch moves only from the commit that was built on.** If something else has moved, made or deleted it since, the commit is built and signed again on what's there now, up to 10 times.
- **If Git has the branch locked,** Meep waits a tenth of a second and tries again, within the same 10. A lock that's still there after that was probably left by a `git` that was stopped, so the error names the file and says to delete it.
- **If the branch is checked out while the commit is signed,** it isn't moved, as when it was checked out to begin with.
- **When it can't be committed,** the client is told why in `NotSaved`, as before, and the edit stays in the running pipeline.
- **Cancelling** also ends the wait for a turn. As before, nothing is committed then.

**Moving it in one step.** LibGit2Sharp can't be told where a branch has to be before it's moved. Its `UpdateTarget` reads the branch again and moves it from wherever it is by then. Looking first and then moving it left a short gap, and with three processes committing as fast as they could, 2 commits of 2,950 were still lost through it. So `LibGit2.cs` calls `git_reference_create_matching` in the native library LibGit2Sharp already carries, which looks and moves while it holds Git's lock. After that, none of the 8,961 commits made that way on a Mac was lost, nor any of 1,011 on a Raspberry Pi 4. The library's name changes with LibGit2Sharp's version, so it's asked for rather than written down.

Three processes committing without a pause is far more than a repository will ever see. Even so, one signed commit in about 35 gave up after its 10 tries, and said so.

Tests are in `PendingBranchTests.cs`. `HeldSigning` holds up `ssh-keygen` by making the signing key a named pipe, so a test can move the branch while a commit is being signed.

## Left as it was

Meep commits the running pipeline's whole text, so if somebody else has changed the same file on `pending`, the next edit replaces their text. Their commit stays in the branch's history, but its change is gone from the file. That's part of Q1021, in [step-8.md](initial-implementation/step-8.md), which asks whether an edit should look for commits it would undo.

*Later on 1 January 2027:* it does now. Q1021 is built, and their change is merged with the edit.

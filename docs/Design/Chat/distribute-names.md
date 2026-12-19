# Names inside a branch Distribute copies

Written 18 December 2026, while building the VS Code graph preview. This pipeline wouldn't build:

```
Interval 1s
    Distribute 2 by msg.Count
        WriteLine "x" as W
```

`meep run` said `This pipeline already has a module called W. (Parameter 'name')`, and `meep lsp` gave `meep/graph` no graph and no problems, so the editor showed nothing at all. Distribute copies the branch under it before anything else sees it (Q53), so the copy has the same `as` name. The loader already meant that to be allowed (`CheckNames` skips copies, and a `Tap W` is refused because "there's more than one of it"), but `PipelineBuilder` refused a second module with a name.

## What was built

- **Copies share the name.** `PipelineBuilder.Sharing(name)` lets more than one module have a name; the loader calls it for each name a Distribute copy carries. Every other name is still one module's alone, and the builder's message now says how to share one.
- **The builder's refusals are diagnostics.** If the builder refuses a module the loader passed (an `ArgumentException`), it's an error on that module's `as` name, or its verb, rather than an exception, without .NET's ` (Parameter 'name')`.
- **`meep lsp` never goes silent.** Any exception while loading an open file becomes an error on its first line, in both `publishDiagnostics` and `meep/graph`'s `problems`, saying it's a fault in Meep, with `current: false`. Tests can give `meep lsp` verbs of their own (`LspSession(verbs: …)`), which is how one checks this with a verb whose parameters throw.
- **The daemon says which copy.** Asking the daemon for a module by a name copies share lists each with its number, `W (#3), W (#4)`, rather than `W, W`.

## Questions

711. What does an `as` name mean on a module inside a branch Distribute copies?

   - **a. Every copy has the name** (recommended, built). It's what `CheckNames` already assumed, and it's how a verb already works for unnamed modules: `fam.WriteLine` finds whichever WriteLine a message came through. So `fam.W` below the copies finds the copy the message went through, which is the only useful answer, and Record and meep:// keep it under one name. What can't work stays refused: `Tap W` from outside, since nothing says which copy to take from. Metrics tag each copy `W`, so their counts add up under one label; the graph tells them apart by key and `copyOf`.
   - **b. Each copy gets its own name**, such as `W`, `W_2`, `W_3`. Then `fam.W` would only find the first copy's messages, and `Tap W` would quietly take from one lane of several, which looks right and isn't.
   - **c. Refuse `as` inside a copied branch**, with a diagnostic on the `as`. Safe, but it takes away `fam.W` there, and a template with names inside couldn't be used under a Distribute.

   Answer: a.

712. Should a reference from inside a copied branch to a module in the same branch find that copy's module? For example `Tap W` written under the Distribute, beside `W`, taking from the W in its own copy. It's refused now, as from outside. I'd leave it until someone needs it: it means tracking which copy each module is in through nested Distributes, and Tap within one branch is rare.

   Answer: No, not yet.

## How many copies

Found while fixing the above: `Distribute N` had no upper bound, and the loader copies the branch before anything else sees it, so `Distribute 10000000` made ten million copies at load. `meep lsp` loads the file at every keystroke, so typing the digits could hang the editor. On this Mac, a branch of two modules took about 0.35 s longer to load with 1,024 copies (2,048 modules made) and 2 s longer with 4,096 copies (8,192 modules); a Pi Zero is several times slower.

713. What bound should Distribute's copies have?

   - **a. Two limits, checked before anything is copied** (recommended, built). One Distribute makes at most **256** copies, reported on its number; and the copies a pipeline's Distributes make add at most **2,048** modules to it, all of them together, nested ones included, reported on the Distribute that would go over, with how many it would add. Each copy handles one message at a time, so 256 is far more than a CPU-bound branch can use and enough for one that waits on the network; the second limit catches nesting (`Distribute 200` under `Distribute 200` is 40,000 modules) and long branches, and keeps loading under half a second here.
   - **b. Only a limit on copies.** Simpler to explain, but nested Distributes multiply past it.
   - **c. Only a limit on modules made.** Covers everything, but `Distribute 1000` over one module would pass, and a thousand lanes is never what's meant.
   - **d. A setting under `defaults`** to raise either limit. Not until someone needs it; the limits are constants beside `CopyDistributedBranches`, `MostCopies` and `MostCopiedModules`.

   Answer: As built.

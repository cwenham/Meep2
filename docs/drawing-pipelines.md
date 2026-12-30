# Drawing a pipeline

How tools that draw a Meep pipeline show it, so that the drawings agree with each other: the VS Code extension's graph preview ([editors/vscode](../editors/vscode/README.md#the-pipeline-graph)) and Synesthesia's canvas. Both draw the graph that `GET /pipelines/{name}/graph` and `meep lsp`'s `meep/graph` give ([lsp-graph.md](Design/Chat/lsp-graph.md)). Written 19 December 2026 (Q710 in [graph-preview.md](Design/Chat/graph-preview.md)).

The rules say what a drawing shows and what it means, not exact colours: each tool takes its colours from its own theme (VS Code's editor theme, Synesthesia's stage themes). Where a rule names a colour, it's a family, such as brown, that a theme keeps for that one meaning.

## Modules and roles

- Every module is drawn as its own mark (a box, a tile), labelled with the name it was given with `as`, or else its verb, with its inflection when it can only be one, as in `Fetch.HTTP`. Under it go its parameters as written, cut short with the whole text on hover. Name modules as the person sees them, never by their keys (`m1`).
- Every role ([`VerbRole`](../src/Meep2.SDK/Modules/Attributes.cs), in the graph as `role`) looks different from every other, by its colour, its shape or both. The seven roles are source, inlet, step, filter, router, outlet and tap; a role a tool doesn't know yet is drawn as a step.
- No role is drawn in red or brown: red means errors, and brown means a tangle (below).
- A Tap is drawn in its Tap line's colour (below), not a role colour of its own, so it reads as belonging to the module it taps.
- A copy that `Distribute` made (`copyOf` is set) is drawn like its original but marked as a copy, as by a dashed edge.
- Hovering a module says what its role means in a sentence, as `roleMeanings` in the extension's `graphModel.ts` does.

## Layout

- Trees go the way indentation reads: a module's children follow it, in the order they're written, and each parent lines up with its first child.
- Separate trees are kept in the order they're written. Beside an editor, where the space is tall and narrow, they stack in one column (Q709).
- A `+` line's link to the line it feeds is part of the tree, as indentation is.

## Lines and arrows

- **Into the pipeline and out of it.** An inlet has a short arrow coming in from outside, and an outlet a short arrow going out. Each is labelled with the message types it carries, as the links' `types` give them, without `ErrorMessage` unless that's all it carries. Types show how the parts talk to each other.
- **Errors.** A line that carries only errors (`port` is `errors`) is dashed. A line in a tree that carries only errors is red.
- **Taps.** A Tap's link is drawn as a line from the tapped module to the Tap, routed around the other marks with room to spare, never through them, with an edge in the background's colour where lines cross. A tapped module's Taps share a hue, a pastel, and a module tapped by several gets a hue unlike its neighbours'.

- **How sensitive it is.** A link's `level` is the most sensitive message it can carry, and it's left out when that's nothing out of the ordinary. From `compromising` up, put a small mark in the line's label: the extension uses `●` for `compromising`, `●●` for `classified` and `●●●` for `grave`, and lists the ones in use in its legend. Leave `delicate` to the hover, which gives the level of any line that has one. Don't colour the line for its level: colour already says whether it's a Tap, carries errors or is refused.
- **Refused.** A link with `refused` is on the way from what makes a message sensitive to a line that would always refuse it, so the pipeline can't load. Draw the whole way in the red that errors have, but heavier and not dashed, with a no-entry mark (`⊘`) in the label and over any other line. The hover gives the reason, which is `refused`'s text. An outlet at the end of the way has the same mark on its arrow out, and that arrow is dashed, since nothing goes. `GET /pipelines/{name}/graph` never has `refused`, since a pipeline that has one can't run.

## Ugly design looks ugly

A drawing's looks are feedback: a well-shaped pipeline should look pleasing, and a tangle should look like one, so the person is nudged to tidy it.

- Count a tapped module's plain Taps and its Taps with `@errors` apart (Q708). One Tap of each kind can hold every branch that listens to a module, and two of a kind are let off, so errors aren't penalised early.
- Past two of a kind, that kind's lines and Taps move from their pastel towards a dull brown, a quarter of the way for each Tap past two, all the way brown at six. Mix in a perceptual space (OKLCH), so the change looks even.
- Beside the drawing, say which module has too many Taps of a kind and that their branches could sit under one Tap, as the extension's legend does. Don't hide the tangle.

Other signs of trouble, such as crossings or long chains, may be shown the same way later (Q707).

## Changes

- When the text changes, marks move from where they were to where they now go over about a second, easing out, rather than jumping. A module keeps its mark across a change of key (`renamed`).
- While the text doesn't load, show the pipeline as it last loaded, dimmed, with the problem beside it.
- A text that doesn't load only because its messages are too sensitive for where they'd go has a graph all the same, which `meep lsp` gives with `current: false` and a `builtFrom` that's the text's own `version`. Draw that one as it is, not dimmed, with the problem beside it. `meep/applyEdits` works on it too, so an edit from the drawing can put it right.

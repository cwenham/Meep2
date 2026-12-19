# The pipeline graph preview in VS Code

Written 18 December 2026. The VS Code extension draws a `.meep` file's pipeline beside it, from `meep lsp`'s `meep/graph` answer ([lsp-graph.md](lsp-graph.md)), and redraws it on every `meep/graphChanged`. No change to `meep lsp` or the daemon was needed: the graph already gives each module's role, the module it's indented under, and every link's types and port. The work is on the branch `graph-preview`. How to use it is in [editors/vscode/README.md](../../../editors/vscode/README.md#the-pipeline-graph).

## What you asked for, and how it's drawn

- **Trees coloured by role.** Left to right, as indentation reads, in the order they're written: ELK's layered layout with model order kept for nodes and for whole trees, and every tree in one graph so they stack in one column. Each parent sits level with its first child (`RIGHTDOWN` alignment), so the drawing reads like the text. Roles take VS Code's chart colours (`--vscode-charts-*`), so every theme sets them: source green, inlet blue, step grey, filter cyan (`terminal.ansiCyan`, since chart yellow and orange looked alike on light themes), router purple, outlet orange.
- **Short, labelled arrows in and out.** An inlet gets an arrow in from outside, labelled with the types its links carry; an outlet gets one out, labelled with the types that reach it. `ErrorMessage` is left out of a label unless it's all the link carries, since every link can carry errors. They're laid out as small nodes beside their boxes, so ELK leaves room for them.
- **Taps as lines, routed around boxes with room to spare.** A Tap's link is an ordinary ELK edge, routed at right angles between layers, with more space between edges and boxes than ELK's default. A test checks that no line passes through a box it doesn't join. Each line has a halo in the background's colour, so crossings stay readable.
- **Pastels that turn brown.** Each tapped module gets a hue, the golden angle from the last, shared by its Taps' lines and the Taps' boxes. Plain Taps and Taps with `@errors` are counted apart (Q708): each kind's colour moves in OKLCH from a pastel towards a dull brown by a quarter for each Tap of that kind past two, reaching brown at six. One Tap of each kind can hold every branch that listens to a module; two of a kind are let off, so errors aren't penalised early. The legend names each module and kind past two, and the one Tap that could hold their branches.

## Other choices

- **Outlets show types, not destinations, on the arrow**, as you asked. The destination is already in the box's second line (the parameters as written).
- **Hover text** names the module as the person sees it, its role in a sentence, every parameter and modifier, what it receives and emits, permissions, trust, and whether Distribute or a template made it. Clicking a box puts the cursor on its line; the box the cursor is in is outlined.
- **Changes ease** over 0.7 seconds: boxes, labels, arrowheads and lines (CSS `d` transitions) move from where they were. Keys from `renamed` carry a box across a change of key. The view follows the drawing until you pan or zoom, and Fit or a double-click puts it back.
- **Text that doesn't load** shows the last graph, dimmed, with the first problem in a banner.
- **elkjs** (EPL 2.0) ships as its own unchanged `elk.bundled.js`, loaded before the page's script, rather than bundled into it, so the extension's code and ELK stay separate files. It's in `THIRD-PARTY-NOTICES.md`.
- **A bug found on the way,** fixed in its own branch and merged to `main` as `2af6f16` ([distribute-names.md](distribute-names.md), Q711–Q713): naming a module inside a `Distribute` branch failed when the pipeline was built, and `meep lsp` reported neither a problem nor a graph for it.
- **The drawing's rules** are written up in [drawing-pipelines.md](../../drawing-pipelines.md) as a convention Synesthesia's drawing can share (Q710).

## Questions

707. Brown is counted per tapped module: its Taps, plain and `@errors` together, past two. The alternative is to count the whole pipeline's Taps, or line crossings, so a pipeline with many modules each tapped twice also goes brown. Per module points at the module to tidy; a whole-pipeline count would catch spaghetti that's spread out. Is per module right?

     **Answer:** Yes. We can look at other ways to visualise bad design later.

708. Two plain Taps of one module (as `Orders` has in the busy sample) could be one Tap with both branches under it, but they stay pastel, since the count is two. Should a second Tap of the same kind (two plain, or two `@errors`) start the browning, so the threshold is one of each rather than two of any?

     **Answer:** Counted separately for each type, so two plain and two `@errors` would be fine. Errors are an important case and I wouldn't want to start penalizing the user early.

709. Separate trees stack in one column, in the order they're written, because a preview beside an editor is usually tall and narrow. ELK could instead pack small trees side by side to fill a wide window. Keep the column?

     **Answer:** Keep the column.

710. Synesthesia draws the same graph. Should the colouring rules here (role colours, pastel to brown past two Taps, types on inlet and outlet arrows) be written up as a shared convention in `docs/`, so both drawings agree?

     **Answer:** Yes, thank you for seeing that.

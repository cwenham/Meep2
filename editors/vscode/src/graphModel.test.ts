// Checks what the graph preview draws for a busy pipeline (fixtures/busy.meep, whose meep/graph answer is
// fixtures/busy-graph.json): its trees, stubs, Taps' colours and advice, and that ELK routes every line around the
// boxes it doesn't join.
import { readFileSync } from "fs";
import { join } from "path";
import { ElkNode, GraphAnswer, Measure, Point, drawingOf, elkGraphOf, isStale, noiseOf, pointsOf, roundedPath, tapColour } from "./graphModel";

// eslint-disable-next-line @typescript-eslint/no-require-imports
const ELK: new () => { layout(graph: unknown): Promise<unknown> } = require("elkjs/lib/elk.bundled.js");
const answer: GraphAnswer = JSON.parse(readFileSync(join(__dirname, "..", "src", "fixtures", "busy-graph.json"), "utf8"));
const graph = answer.graph!;
const failures: string[] = [];
function check(ok: boolean, what: string): void {
  if (!ok) failures.push(what);
}
const keyOf = (name: string): string => graph.modules.find((m) => m.name === name || m.module === name)!.key;

const drawing = drawingOf(graph);

// Lines: indentation and + lines make trees; Taps' lines are their own kind.
const kinds = (kind: string) => drawing.lines.filter((l) => l.kind === kind);
check(kinds("tap").length === 7, `There are ${kinds("tap").length} Tap lines, not 7.`);
check(kinds("other").length === 0, `There are ${kinds("other").length} lines that are neither tree nor Tap.`);
const feeders = drawing.lines.filter((l) => l.to === keyOf("WriteLine #11"));
check(feeders.length === 2 && feeders.every((l) => l.kind === "tree"), "The + lines' links to the line they feed aren't drawn as tree lines.");

// Taps: a module's Tap lines share a hue, and go browner the more Taps it has.
const parse = kinds("tap").filter((l) => l.from === keyOf("Parse"));
const orders = kinds("tap").filter((l) => l.from === keyOf("Orders"));
// Plain Taps and Taps with @errors are counted apart: Parse has three with @errors, which brown a quarter, and two
// plain ones, which don't.
const parseErrors = parse.filter((l) => l.errors);
const parsePlain = parse.filter((l) => !l.errors);
check(parseErrors.length === 3 && parseErrors.every((l) => l.noise === 0.25), `Parse's @errors Tap lines' noise is ${parseErrors.map((l) => l.noise)}, not 0.25 for each of 3.`);
check(parsePlain.length === 2 && parsePlain.every((l) => l.noise === 0), `Parse's plain Tap lines' noise is ${parsePlain.map((l) => l.noise)}, not 0 for each of 2.`);
check(orders.length === 2 && orders.every((l) => l.noise === 0), `Orders' Tap lines' noise is ${orders.map((l) => l.noise)}, not 0 for each of 2.`);
check(new Set(parse.map((l) => l.hue)).size === 1, "Parse's Tap lines don't share a hue.");
check(parse[0].hue !== orders[0].hue, "Parse's and Orders' Tap lines have the same hue.");
check(parse.filter((l) => l.errors).every((l) => l.label === "errors"), "A Tap line carrying only errors isn't labelled errors.");
const tapBox = drawing.boxes.find((b) => b.key === parseErrors[0].to)!;
check(tapBox.tap?.hue === parse[0].hue && tapBox.tap?.noise === 0.25, "A Tap's box doesn't take its line's colour.");
const plainBox = drawing.boxes.find((b) => b.key === parsePlain[0].to)!;
check(plainBox.tap?.noise === 0, "A plain Tap's box browns with the Taps with @errors.");

// Stubs: messages in from outside and out of the pipeline, labelled with their types, errors left out unless they're all
// there is.
const stub = (name: string, side: string) => drawing.stubs.find((s) => s.module === keyOf(name) && s.side === side)?.label;
check(stub("Orders", "in") === "HttpRequest", `Orders' stub says ${stub("Orders", "in")}, not HttpRequest.`);
check(stub("Chat", "in") === "TcpMessage", `Chat's stub says ${stub("Chat", "in")}, not TcpMessage.`);
check(stub("WriteLine #11", "out") === "Tick", `WriteLine #11's stub says ${stub("WriteLine #11", "out")}, not Tick.`);
check(stub("Save #6", "out") === "FileText | HttpResponse", `Save #6's stub says ${stub("Save #6", "out")}.`);
check(stub("WriteLine #20", "out") === "ErrorMessage", `WriteLine #20, which only gets errors, says ${stub("WriteLine #20", "out")}.`);
check(drawing.stubs.length === 2 + 11, `There are ${drawing.stubs.length} stubs, not 13 (2 inlets, 11 outlets).`);

// Boxes: names first, then the verb and what's written.
const box = (name: string) => drawing.boxes.find((b) => b.key === keyOf(name))!;
check(box("Parse").title === "Parse" && box("Parse").detail === 'Extract.JSON "$.order"', `Parse's box says ${box("Parse").title} / ${box("Parse").detail}.`);
check(box("Fetch #5").title === "Fetch", "A Fetch that may be HTTP or File isn't titled Fetch.");
check(box("Fetch #7").copy, "Distribute's copy of Fetch isn't marked as a copy.");
check(box("Tap #19").detail === "Parse @errors", `Tap #19's detail is ${box("Tap #19").detail}.`);

// Advice: only for a module with more than two Taps of a kind, saying how to need fewer.
check(drawing.advice.length === 1 && drawing.advice[0].module === keyOf("Parse"), `Advice is for ${drawing.advice.map((a) => a.module)}, not only Parse.`);
check(drawing.advice[0]?.text === "Parse has 3 Taps with @errors, so their lines turn brown. Their branches could all sit under one Tap Parse @errors.",
  `The advice says: ${drawing.advice[0]?.text}`);

// Two more plain Taps of Parse make four, which brown its plain lines halfway and bring advice of their own.
const busier = structuredClone(graph);
for (const extra of ["m29", "m30"]) {
  busier.modules.push({ ...structuredClone(graph.modules.find((m) => m.key === "m25")!), key: extra, module: `Tap #${extra.slice(1)}` });
  busier.links.push({ ...structuredClone(graph.links.find((l) => l.key === "m2>m25")!), key: `m2>${extra}`, to: extra });
}
const busierDrawing = drawingOf(busier);
const busierPlain = busierDrawing.lines.filter((l) => l.kind === "tap" && l.from === keyOf("Parse") && !l.errors);
check(busierPlain.length === 4 && busierPlain.every((l) => l.noise === 0.5), `Four plain Taps' noise is ${busierPlain.map((l) => l.noise)}, not 0.5.`);
check(busierDrawing.advice.length === 2 && busierDrawing.advice[0].text.startsWith("Parse has 4 Taps,"), `With four plain Taps, the advice is: ${busierDrawing.advice.map((a) => a.text).join(" / ")}`);

// How sensitive what a line carries is: nothing said of it in a pipeline that marks nothing.
check(drawing.levels.length === 0 && !drawing.refused, "A pipeline that marks nothing has levels in its legend.");
check(drawing.lines.every((l) => l.refused === undefined && l.hover.length === 1), "A line that nothing's said of says more than what it carries.");

// Marks from compromising up, on tree lines and beside a Tap line's own label, and a refused way in red with its reason.
const marked = structuredClone(graph);
const linkOf = (key: string) => marked.links.find((l) => l.key === key)!;
const lineOf = (key: string) => markedDrawing.lines.find((l) => l.key === key)!;
const [plainTree, refusedTree] = kinds("tree");
linkOf(plainTree.key).level = "delicate";
linkOf(parsePlain[0].key).level = "classified";
linkOf(parseErrors[0].key).level = "compromising";
Object.assign(linkOf(refusedTree.key), { level: "compromising", refused: "What reaches Send is compromising." });
const markedDrawing = drawingOf(marked);
check(lineOf(plainTree.key).label === undefined && lineOf(plainTree.key).hover[1] === "What it carries can be delicate.", "A line that can carry delicate messages has a mark, or its hover doesn't say so.");
check(lineOf(parsePlain[0].key).label === "●●", `A classified line's label is ${lineOf(parsePlain[0].key).label}.`);
check(lineOf(parseErrors[0].key).label === "errors ●", `A compromising errors line's label is ${lineOf(parseErrors[0].key).label}.`);
check(lineOf(refusedTree.key).label === "⊘ ●" && lineOf(refusedTree.key).refused !== undefined, `A refused line's label is ${lineOf(refusedTree.key).label}.`);
check(lineOf(refusedTree.key).hover[2]?.endsWith("What reaches Send is compromising.") === true, `A refused line's hover says ${lineOf(refusedTree.key).hover.join(" / ")}.`);
const [saves, passes] = ["Save #6", "WriteLine #11"].map(keyOf);
const refusing = structuredClone(graph);
refusing.links.find((l) => l.to === saves)!.refused = "Too sensitive.";
refusing.links.find((l) => l.to === passes)!.refused = "Too sensitive.";
refusing.links.push({ key: "x", from: passes, to: saves, input: 1, port: "main", types: ["Tick"], refused: "Too sensitive." });
const stubOut = (key: string) => drawingOf(refusing).stubs.find((s) => s.module === key && s.side === "out")!;
check(stubOut(saves).refused === "Too sensitive." && stubOut(saves).label.startsWith("⊘ "), `The arrow out of an outlet that would refuse says ${stubOut(saves).label}.`);
check(stubOut(passes).refused === undefined, "The arrow out of an outlet the refused way only goes through is refused.");
check(markedDrawing.levels.join() === "compromising,classified" && markedDrawing.refused, `The legend has ${markedDrawing.levels.join()}.`);

// A text that's only refused is drawn as it is now, not dimmed as an earlier one is.
check(!isStale({ ...answer, version: 4, current: true, builtFrom: 4 }), "A graph of the text as it loads is stale.");
check(!isStale({ ...answer, version: 4, current: false, builtFrom: 4 }), "A graph of the text as it's refused is stale.");
check(isStale({ ...answer, version: 4, current: false, builtFrom: 3 }), "A graph of an earlier text isn't stale.");

// Colours: pastel to brown.
check([1, 2, 3, 4, 6, 9].map(noiseOf).join() === "0,0,0.25,0.5,1,1", `noiseOf gives ${[1, 2, 3, 4, 6, 9].map(noiseOf)}.`);
check(tapColour(200, 0, true) === "oklch(0.840 0.110 200.0)", `A pastel is ${tapColour(200, 0, true)}.`);
check(tapColour(200, 1, true) === "oklch(0.500 0.050 55.0)", `Brown is ${tapColour(200, 1, true)}.`);
check(tapColour(10, 0.5, false).endsWith(" 32.5)"), `Halfway from hue 10 to brown's 55 is ${tapColour(10, 0.5, false)}.`);

// Paths: corners rounded, but no more than half a short leg.
check(roundedPath([{ x: 0, y: 0 }, { x: 10, y: 0 }, { x: 10, y: 4 }]) === "M0,0 L8,0 Q10,0 10,2 L10,4", `A rounded path is ${roundedPath([{ x: 0, y: 0 }, { x: 10, y: 0 }, { x: 10, y: 4 }])}.`);

// Layout: written order kept, and lines go around boxes they don't join.
const measure: Measure = { title: (t) => t.length * 7.5, detail: (t) => t.length * 7.2, label: (t) => t.length * 6 };
new ELK().layout(elkGraphOf(drawing, measure) as never).then((laid) => {
  const nodes = new Map(((laid as ElkNode).children ?? []).map((n) => [n.id, n]));
  const y = (name: string) => nodes.get(keyOf(name))!.y!;
  check(y("Orders") < y("Interval #9") && y("Interval #9") < y("Chat"),
    `The trees aren't in the order they're written: Orders at ${y("Orders")}, Interval #9 at ${y("Interval #9")}, Chat at ${y("Chat")}.`);
  check(drawing.boxes.every((b) => nodes.get(b.key)?.x !== undefined), "Not every box was placed.");
  for (const edge of (laid as ElkNode).edges ?? []) {
    const points = pointsOf(edge);
    check(points.length >= 2, `${edge.id} wasn't routed.`);
    const ends = new Set([...edge.sources, ...edge.targets]);
    for (const node of nodes.values()) {
      if (ends.has(node.id)) continue;
      for (let i = 1; i < points.length; i++) {
        if (crosses(points[i - 1], points[i], node)) failures.push(`${edge.id} goes through ${node.id}.`);
      }
    }
  }
  if (failures.length > 0) {
    console.error(failures.join("\n"));
    process.exit(1);
  }
  console.log("The graph preview draws trees, stubs, Taps in colours that brown with use, advice, and lines around the boxes.");
});

// Whether a horizontal or vertical leg passes through a node's inside.
function crosses(a: Point, b: Point, node: ElkNode): boolean {
  const [left, top, right, bottom] = [node.x! + 1, node.y! + 1, node.x! + node.width! - 1, node.y! + node.height! - 1];
  if (a.y === b.y) return a.y > top && a.y < bottom && Math.max(a.x, b.x) > left && Math.min(a.x, b.x) < right;
  if (a.x === b.x) return a.x > left && a.x < right && Math.max(a.y, b.y) > top && Math.min(a.y, b.y) < bottom;
  return false;
}

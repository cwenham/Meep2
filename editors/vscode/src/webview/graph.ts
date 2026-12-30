// The graph preview's page: lays out what graphModel says to draw with elkjs, draws it as SVG in the theme's colours,
// and eases from one layout to the next as the pipeline's text changes.
import {
  Box, Drawing, ElkEdge, ElkNode, GraphAnswer, Line, Measure, Point, Role, Span, Stub,
  boxSizes, drawingOf, elkGraphOf, isStale, levelMarks, pointsOf, roleMeanings, roles, roundedPath, tapColour,
} from "../graphModel";

interface VsCodeApi {
  postMessage(message: unknown): void;
  setState(state: unknown): void;
}
declare function acquireVsCodeApi(): VsCodeApi;
// elkjs's own elk.bundled.js, loaded unchanged before this script (it's under the EPL, so it stays a file of its own).
declare const ELK: new () => { layout(graph: unknown): Promise<unknown> };

type ToWebview =
  | { type: "graph"; answer: GraphAnswer }
  | { type: "cursor"; file: string; line: number }
  | { type: "status"; text: string };

const vscode = acquireVsCodeApi();
vscode.setState({ uri: document.body.dataset.uri });
const elk = new ELK();
const svgNs = "http://www.w3.org/2000/svg";

// The page: a banner for problems, the drawing, the legend, a Fit button and hover text.
const banner = element("div", "banner");
const empty = element("div", "empty");
const svg = document.createElementNS(svgNs, "svg");
svg.classList.add("graph");
const viewport = svgElement("g", "viewport");
const lineLayer = svgElement("g", "lines");
const stubLayer = svgElement("g", "stubs");
const boxLayer = svgElement("g", "boxes");
viewport.append(lineLayer, stubLayer, boxLayer);
svg.append(viewport);
const legend = element("div", "legend");
const fit = element("button", "fit");
fit.textContent = "Fit";
fit.title = "Fit the whole pipeline in the window (or double-click the background).";
const hover = element("div", "hover");
document.body.append(svg, banner, empty, legend, fit, hover);
empty.textContent = "Waiting for meep lsp…";

// The latest drawing and where ELK put everything, by key.
let drawing: Drawing | undefined;
let modules = new Map<string, Box>();
let size = { width: 0, height: 0 };
let laidOutOnce = false;
let cursor: { file: string; line: number } | undefined;
let layoutRun = 0;

// The view: where the drawing's origin is and how far it's zoomed. It follows the drawing until the person pans or
// zooms, and fits again on Fit or a double-click.
let view = { x: 0, y: 0, scale: 1 };
let following = true;

window.addEventListener("message", (event: MessageEvent<ToWebview>) => {
  const message = event.data;
  if (message.type === "graph") void show(message.answer);
  else if (message.type === "cursor") {
    cursor = { file: message.file, line: message.line };
    markCursor();
  } else if (message.type === "status") {
    banner.textContent = message.text;
    banner.classList.add("shown");
  }
});

async function show(answer: GraphAnswer): Promise<void> {
  const problem = answer.problems[0];
  const where = problem ? ` (line ${problem.range.start.line + 1})` : "";
  if (!answer.graph) {
    banner.classList.remove("shown");
    empty.textContent = problem ? `Nothing to draw until the pipeline loads: ${problem.message}${where}` : "Nothing to draw yet.";
    empty.classList.add("shown");
    svg.classList.add("hidden");
    return;
  }
  empty.classList.remove("shown");
  svg.classList.remove("hidden");
  const stale = isStale(answer);
  if (!answer.current && problem) {
    banner.textContent = `${stale ? "This is the pipeline as it last loaded. It doesn't load now" : "This doesn't load"}: ${problem.message}${where}`;
    banner.classList.add("shown");
  } else {
    banner.classList.remove("shown");
  }
  svg.classList.toggle("stale", stale);

  const next = drawingOf(answer.graph);
  const run = ++layoutRun;
  const laid = (await elk.layout(elkGraphOf(next, measure))) as ElkNode;
  if (run !== layoutRun) return;
  rename(answer.renamed);
  drawing = next;
  modules = new Map(next.boxes.map((b) => [b.key, b]));
  draw(next, laid);
  drawLegend(next);
  if (following) fitView(laidOutOnce);
  laidOutOnce = true;
  markCursor();
}

// Measuring text with the fonts the page draws it in.
const canvas = document.createElement("canvas").getContext("2d")!;
const style = getComputedStyle(document.body);
const fonts = {
  title: `600 13px ${style.getPropertyValue("--vscode-font-family") || "sans-serif"}`,
  detail: `12px ${style.getPropertyValue("--vscode-editor-font-family") || "monospace"}`,
  label: `11px ${style.getPropertyValue("--vscode-font-family") || "sans-serif"}`,
};
function width(font: string, text: string): number {
  canvas.font = font;
  return canvas.measureText(text).width;
}
const measure: Measure = {
  title: (text) => width(fonts.title, text),
  detail: (text) => width(fonts.detail, text),
  label: (text) => width(fonts.label, text),
};

// Elements already drawn, by key, so a change moves them rather than drawing them again.
const drawn = new Map<string, SVGGElement>();

// When the text's change gave modules new keys, their elements take the new ones, so they move rather than reappear.
function rename(renamed: Record<string, string> | undefined): void {
  if (!renamed) return;
  const moved = new Map<string, SVGGElement>();
  for (const [from, to] of Object.entries(renamed)) {
    const g = drawn.get(from);
    if (g) {
      drawn.delete(from);
      moved.set(to, g);
    }
  }
  for (const [key, g] of moved) drawn.set(key, g);
}

function draw(next: Drawing, laid: ElkNode): void {
  size = { width: laid.width ?? 0, height: laid.height ?? 0 };
  const nodes = new Map((laid.children ?? []).map((n) => [n.id, n]));
  const edges = new Map((laid.edges ?? []).map((e) => [e.id, e]));
  const seen = new Set<string>();
  svg.classList.toggle("easing", laidOutOnce);

  for (const box of next.boxes) {
    const node = nodes.get(box.key);
    if (node) seen.add(drawBox(box, node));
  }
  for (const stub of next.stubs) {
    const node = nodes.get(stub.key);
    const edge = edges.get(`${stub.key}:edge`);
    if (node && edge) seen.add(drawStub(stub, node, edge));
  }
  // Lines drawn later sit on top: tree lines first, then other links, then Taps' lines, and a refused way over all of them.
  const order: Record<Line["kind"], number> = { tree: 0, other: 1, tap: 2 };
  const height = (line: Line) => (line.refused ? 3 : order[line.kind]);
  for (const line of [...next.lines].sort((a, b) => height(a) - height(b))) {
    const edge = edges.get(line.key);
    if (edge) seen.add(drawLine(line, edge));
  }
  for (const [key, g] of drawn) {
    if (!seen.has(key)) {
      g.remove();
      drawn.delete(key);
    }
  }
}

function drawBox(box: Box, node: ElkNode): string {
  const id = `box:${box.key}`;
  const g = take(id, boxLayer, "box");
  g.setAttribute("class", `box role-${box.role}${box.copy ? " copy" : ""}`);
  g.dataset.key = box.key;
  if (box.tap) g.style.setProperty("--role", tapColour(box.tap.hue, box.tap.noise, darkTheme()));
  else g.style.removeProperty("--role");
  g.style.transform = `translate(${node.x}px, ${node.y}px)`;
  g.replaceChildren();
  const rect = svgElement("rect");
  attributes(rect, { width: node.width!, height: node.height!, rx: 6 });
  const title = svgElement("text", "title");
  attributes(title, { x: boxSizes.padX, y: 16 });
  title.textContent = box.title;
  g.append(rect, title);
  if (box.locked) {
    const lock = svgElement("text", "lock");
    attributes(lock, { x: node.width! - boxSizes.padX - 10, y: 16 });
    lock.textContent = "🔒";
    g.append(lock);
  }
  if (box.detail) {
    const detail = svgElement("text", "detail");
    attributes(detail, { x: boxSizes.padX, y: boxSizes.titleHeight + 11 });
    detail.textContent = box.detail;
    g.append(detail);
  }
  g.onclick = () => reveal(box.span);
  hoverWith(g, () => box.hover);
  return id;
}

function drawStub(stub: Stub, node: ElkNode, edge: ElkEdge): string {
  const id = `stub:${stub.key}`;
  const g = take(id, stubLayer, "stub");
  g.setAttribute("class", `stub ${stub.side}${stub.refused ? " refused" : ""}`);
  const points = pointsOf(edge);
  const path = child(g, "path", "arrow");
  path.style.setProperty("d", `path("${roundedPath(points)}")`);
  placeArrowhead(g, points);
  const text = child(g, "text", "label");
  attributes(text, { x: 0, y: 11 });
  text.style.transform = `translate(${node.x! + 2}px, ${node.y!}px)`;
  text.textContent = stub.label;
  hoverWith(g, () => stub.hover);
  return id;
}

function drawLine(line: Line, edge: ElkEdge): string {
  const id = `line:${line.key}`;
  const g = take(id, lineLayer, "line");
  g.setAttribute("class", `line ${line.kind}${line.errors ? " errors" : ""}${line.refused ? " refused" : ""}`);
  g.dataset.from = line.from;
  g.dataset.to = line.to;
  if (line.kind === "tap") g.style.setProperty("--tap", tapColour(line.hue!, line.noise!, darkTheme()));
  const points = pointsOf(edge);
  const d = `path("${roundedPath(points)}")`;
  // Reuse the paths so a change eases each from where it was.
  let [halo, path, hit] = Array.from(g.querySelectorAll<SVGPathElement>("path.halo, path.stroke, path.hit"));
  if (!halo) {
    halo = svgElement("path", "halo");
    path = svgElement("path", "stroke");
    hit = svgElement("path", "hit");
    g.append(halo, path, hit);
  }
  for (const p of [halo, path, hit]) p.style.setProperty("d", d);
  placeArrowhead(g, points, hit);
  const label = edge.labels?.[0];
  if (line.label && label) {
    const text = child(g, "text", "label", hit);
    attributes(text, { x: 0, y: 10 });
    text.style.transform = `translate(${(label.x ?? 0) + 2}px, ${label.y ?? 0}px)`;
    text.textContent = line.label;
  } else {
    g.querySelector(".label")?.remove();
  }
  hoverWith(g, () => line.hover);
  return id;
}

// A filled arrowhead at a path's end, pointing along its last leg; kept from one layout to the next, so it eases too.
function placeArrowhead(g: SVGGElement, points: Point[], before?: Element): void {
  const head = child(g, "path", "head", before);
  const end = points[points.length - 1];
  const from = points[points.length - 2] ?? { x: end.x - 1, y: end.y };
  const angle = Math.atan2(end.y - from.y, end.x - from.x) * (180 / Math.PI);
  head.setAttribute("d", "M0,0 L-7,-3.5 L-7,3.5 Z");
  head.style.transform = `translate(${end.x}px, ${end.y}px) rotate(${angle}deg)`;
}

// A group's child with this class, made if it isn't there yet.
function child<K extends keyof SVGElementTagNameMap>(g: SVGGElement, tag: K, className: string, before?: Element): SVGElementTagNameMap[K] {
  const found = g.querySelector<SVGElementTagNameMap[K]>(`:scope > ${tag}.${className}`);
  if (found) return found;
  const made = svgElement(tag, className);
  if (before) g.insertBefore(made, before);
  else g.append(made);
  return made;
}

function take(id: string, layer: SVGGElement, kind: string): SVGGElement {
  let g = drawn.get(id);
  if (!g) {
    g = svgElement("g", kind);
    g.classList.add("entering");
    layer.append(g);
    drawn.set(id, g);
    requestAnimationFrame(() => requestAnimationFrame(() => g!.classList.remove("entering")));
  }
  return g;
}

function reveal(span: Span): void {
  vscode.postMessage({ type: "reveal", span });
}

// Marks the module the editor's cursor is in, and the lines to and from it.
function markCursor(): void {
  const at = cursor
    ? [...modules.values()].filter((b) => b.span.file === cursor!.file && b.span.startLine <= cursor!.line && cursor!.line <= b.span.endLine)
    : [];
  const keys = new Set(at.map((b) => b.key));
  for (const g of boxLayer.querySelectorAll<SVGGElement>("g.box")) g.classList.toggle("at-cursor", keys.has(g.dataset.key!));
  for (const g of lineLayer.querySelectorAll<SVGGElement>("g.line")) {
    g.classList.toggle("at-cursor", keys.has(g.dataset.from!) || keys.has(g.dataset.to!));
  }
}

function drawLegend({ advice, levels, refused }: Drawing): void {
  legend.replaceChildren();
  const list = element("div", "roles");
  for (const role of roles as Role[]) {
    const item = element("span", `role role-${role}`);
    item.textContent = role;
    item.title = role === "tap"
      ? `${roleMeanings[role]} A Tap and its line share a pastel colour, which turns brown as the module it taps gets more than two Taps of its kind (plain, or with @errors).`
      : roleMeanings[role];
    list.append(item);
  }
  for (const level of levels) {
    const item = element("span", "level");
    item.textContent = `${levelMarks[level]} ${level}`;
    item.title = `A line with this mark can carry messages that are ${level}.`;
    list.append(item);
  }
  if (refused) {
    const item = element("span", "refused");
    item.textContent = "⊘ refused";
    item.title = "The way messages too sensitive for where they'd go would take to get there. The pipeline can't load until they can't, or may.";
    list.append(item);
  }
  legend.append(list);
  for (const item of advice) {
    const line = element("div", "advice");
    const swatch = element("span", "swatch");
    swatch.style.background = tapColour(item.hue, item.noise, darkTheme());
    const text = element("span");
    text.textContent = item.text;
    line.append(swatch, text);
    line.title = "Click to show the module that's tapped.";
    line.onclick = () => {
      const box = modules.get(item.module);
      if (box) reveal(box.span);
    };
    legend.append(line);
  }
}

// Hover text, under the pointer and kept inside the window. Each element's text is set on every redraw, but its
// listeners only once.
const hoverTexts = new WeakMap<Element, () => string[]>();
function hoverWith(target: Element, lines: () => string[]): void {
  const listening = hoverTexts.has(target);
  hoverTexts.set(target, lines);
  if (listening) return;
  target.addEventListener("pointerenter", () => {
    hover.replaceChildren(...(hoverTexts.get(target)?.() ?? []).map((text, i) => {
      const line = element("div", i === 0 ? "first" : "");
      line.textContent = text;
      return line;
    }));
    hover.classList.add("shown");
  });
  target.addEventListener("pointermove", (event) => {
    const e = event as PointerEvent;
    const x = Math.min(e.clientX + 14, window.innerWidth - hover.offsetWidth - 8);
    const y = e.clientY + 18 + hover.offsetHeight > window.innerHeight ? e.clientY - hover.offsetHeight - 10 : e.clientY + 18;
    hover.style.left = `${Math.max(4, x)}px`;
    hover.style.top = `${Math.max(4, y)}px`;
  });
  target.addEventListener("pointerleave", () => hover.classList.remove("shown"));
}

// Panning and zooming: a two-finger scroll or a drag on the background pans, and a pinch or ⌘-scroll zooms.
function applyView(ease: boolean): void {
  viewport.classList.toggle("easing", ease);
  viewport.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.scale})`;
}

function fitView(ease: boolean): void {
  const bounds = svg.getBoundingClientRect();
  if (size.width === 0 || bounds.width === 0) return;
  const scale = Math.min(1.25, bounds.width / size.width, (bounds.height - legend.offsetHeight) / size.height);
  view = { scale, x: (bounds.width - size.width * scale) / 2, y: Math.max(0, (bounds.height - legend.offsetHeight - size.height * scale) / 2) };
  applyView(ease);
}

svg.addEventListener("wheel", (event) => {
  event.preventDefault();
  following = false;
  if (event.ctrlKey || event.metaKey) {
    const factor = Math.exp(-event.deltaY * 0.01);
    const scale = Math.min(4, Math.max(0.1, view.scale * factor));
    const bounds = svg.getBoundingClientRect();
    const px = event.clientX - bounds.left;
    const py = event.clientY - bounds.top;
    view = { scale, x: px - ((px - view.x) * scale) / view.scale, y: py - ((py - view.y) * scale) / view.scale };
  } else {
    view = { ...view, x: view.x - event.deltaX, y: view.y - event.deltaY };
  }
  applyView(false);
}, { passive: false });

let dragging: { x: number; y: number } | undefined;
svg.addEventListener("pointerdown", (event) => {
  if ((event.target as Element).closest("g.box, g.line, g.stub")) return;
  dragging = { x: event.clientX - view.x, y: event.clientY - view.y };
  svg.setPointerCapture(event.pointerId);
  svg.classList.add("panning");
});
svg.addEventListener("pointermove", (event) => {
  if (!dragging) return;
  following = false;
  view = { ...view, x: event.clientX - dragging.x, y: event.clientY - dragging.y };
  applyView(false);
});
svg.addEventListener("pointerup", () => {
  dragging = undefined;
  svg.classList.remove("panning");
});
svg.addEventListener("dblclick", (event) => {
  if ((event.target as Element).closest("g.box")) return;
  following = true;
  fitView(true);
});
fit.addEventListener("click", () => {
  following = true;
  fitView(true);
});
window.addEventListener("resize", () => following && fitView(false));

// VS Code changes the body's class when the theme changes; Tap lines' colours depend on whether it's dark.
function darkTheme(): boolean {
  return !document.body.classList.contains("vscode-light") && !document.body.classList.contains("vscode-high-contrast-light");
}
new MutationObserver(() => {
  if (!drawing) return;
  for (const line of drawing.lines) {
    if (line.kind === "tap") drawn.get(`line:${line.key}`)?.style.setProperty("--tap", tapColour(line.hue!, line.noise!, darkTheme()));
  }
  for (const box of drawing.boxes) {
    if (box.tap) drawn.get(`box:${box.key}`)?.style.setProperty("--role", tapColour(box.tap.hue, box.tap.noise, darkTheme()));
  }
  drawLegend(drawing);
}).observe(document.body, { attributes: true, attributeFilter: ["class"] });

function element<K extends keyof HTMLElementTagNameMap>(tag: K, className = ""): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  if (className) e.className = className;
  return e;
}

function svgElement<K extends keyof SVGElementTagNameMap>(tag: K, className = ""): SVGElementTagNameMap[K] {
  const e = document.createElementNS(svgNs, tag);
  if (className) e.setAttribute("class", className);
  return e;
}

function attributes(e: Element, values: Record<string, string | number>): void {
  for (const [name, value] of Object.entries(values)) e.setAttribute(name, String(value));
}

vscode.postMessage({ type: "ready" });

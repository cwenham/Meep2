// What the graph preview draws, worked out from meep lsp's meep/graph answer, without touching the DOM, so it runs in
// the webview and in Node's tests alike. The webview measures text and draws; everything else is here.

/** Where something is written. Lines and columns count from 1. */
export interface Span {
  file: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
}

/** One of a module's parameters, as written. */
export interface GraphParameter {
  name?: string;
  text: string;
  span: Span;
}

/** One of a module's @ modifiers, as written. */
export interface GraphModifier {
  name: string;
  value?: string;
  span: Span;
}

/** A module, as meep/graph gives it (GraphModule in src/Meep2.Client/Contracts). */
export interface GraphModule {
  key: string;
  number: number;
  module: string;
  verb: string;
  role: string;
  inflections: string[];
  parameters: GraphParameter[];
  modifiers: GraphModifier[];
  span: Span;
  name?: string;
  plugin?: string;
  under?: string;
  feeder?: boolean;
  copyOf?: string;
  permissions?: string[];
  trust?: string[];
  templates?: { template: string; span: Span }[];
  include?: { path: string; span: Span };
  /** A short form of what its parameters mean, such as an Interval's "07:00 Mon–Fri". */
  summary?: string;
}

/** A link: everything one module emits goes to another. */
export interface GraphLink {
  key: string;
  from: string;
  to: string;
  input: number;
  port: string;
  types: string[];
  undeclared?: boolean;
  /** How sensitive what it carries can be, such as "compromising", if anything says (Q858). */
  level?: string;
  /** Why the text can't load, if what it carries is on its way to a line that would always refuse it. */
  refused?: string;
}

/** A pipeline as a graph. */
export interface PipelineGraph {
  name: string;
  path: string;
  version: number;
  modules: GraphModule[];
  links: GraphLink[];
}

/** An error that stops the text loading, with an LSP range counting from 0. */
export interface GraphProblem {
  uri: string;
  range: { start: { line: number; character: number }; end: { line: number; character: number } };
  message: string;
}

/** meep/graph's answer, and meep/graphChanged's. */
export interface GraphAnswer {
  uri: string;
  version: number;
  /** Whether the graph is of the text as it is now, and the text loads. */
  current: boolean;
  graph: PipelineGraph | null;
  /** The version of the text the graph is of: this one, though it isn't current, if it's only refused. */
  builtFrom: number | null;
  problems: GraphProblem[];
  renamed?: Record<string, string>;
}

/** What a verb does with messages (VerbRole in src/Meep2.SDK/Modules/Attributes.cs). */
export type Role = "source" | "inlet" | "filter" | "outlet" | "tap" | "router" | "step";

/** Each role in a sentence, for hover text and the legend. */
export const roleMeanings: Record<Role, string> = {
  source: "Makes messages itself, as Interval and Read do.",
  inlet: "Brings messages in from outside the pipeline, as Listen does from the network.",
  step: "Takes messages in and does something with them, such as fetching, reshaping or combining them.",
  filter: "Passes on some of the messages it receives, unchanged, and drops the rest, as Where does.",
  router: "Spreads messages over copies of the branch beneath it, as Distribute does.",
  outlet: "Sends messages out of the pipeline, as Send, Save and WriteLine do.",
  tap: "Receives another module's messages without being indented under it.",
};

/** The roles in the order the legend lists them. */
export const roles: Role[] = ["source", "inlet", "step", "filter", "router", "outlet", "tap"];

/** A module's box. */
export interface Box {
  key: string;
  role: Role;
  /** Its name if it has one, else its verb and inflection, such as Fetch.HTTP. */
  title: string;
  /** Its parameters and modifiers as written, cut short. */
  detail: string;
  /** Lines of hover text. */
  hover: string[];
  span: Span;
  /** Whether Distribute made it as a copy of another module's branch. */
  copy: boolean;
  /** Whether a message needs permissions to reach it. */
  locked: boolean;
  /** For a Tap: the hue and noise of the line to it, so it takes its line's colour. */
  tap?: { hue: number; noise: number };
}

/** A short arrow at the edge of the pipeline: messages coming in from outside, or going out. */
export interface Stub {
  key: string;
  module: string;
  side: "in" | "out";
  /** The message types it carries, such as HttpRequest. */
  label: string;
  /** Lines of hover text. */
  hover: string[];
  /** For an outlet that would refuse what reaches it: why. */
  refused?: string;
}

/** What a line stands for. */
export type LineKind = "tree" | "tap" | "other";

/** A line between two boxes. */
export interface Line {
  key: string;
  from: string;
  to: string;
  kind: LineKind;
  /** Whether it carries only errors. */
  errors: boolean;
  label?: string;
  /** Lines of hover text. */
  hover: string[];
  /** For a Tap's line: the hue its tapped module's lines share, in degrees. */
  hue?: number;
  /** For a Tap's line: how far its colour has gone from pastel to brown, from 0 to 1 (noiseOf). */
  noise?: number;
  /** For a line on the way to one that would refuse what it carries: why. */
  refused?: string;
}

/** Advice about the pipeline's shape, shown under the legend. */
export interface Advice {
  /** The tapped module it's about. */
  module: string;
  text: string;
  hue: number;
  noise: number;
}

/** Everything the preview draws. */
export interface Drawing {
  boxes: Box[];
  stubs: Stub[];
  lines: Line[];
  advice: Advice[];
  /** The levels its lines are marked with, from the least sensitive, for the legend. */
  levels: string[];
  /** Whether any line is on the way to one that would refuse what it carries. */
  refused: boolean;
}

const errorType = "ErrorMessage";
const detailLength = 44;

/**
 * How far a tapped module's Tap lines go from pastel towards brown, by how many Taps of their kind it has (plain or
 * @errors, counted apart): none for one or two, then a quarter more for each past two, all the way brown at six.
 * One Tap of each kind can hold every branch that listens to a module, so a few more are a tangle worth tidying; two
 * of a kind are let off, so errors aren't penalised early (Q707, Q708).
 */
export function noiseOf(taps: number): number {
  return Math.min(1, Math.max(0, (taps - 2) / 4));
}

/**
 * A Tap line's colour, as CSS: a pastel of its hue when noise is 0, a dull brown when it's 1, and between them in
 * OKLCH so the change looks even. Darker on a light theme, so the pastels still show on white.
 */
export function tapColour(hue: number, noise: number, dark: boolean): string {
  const pastel = dark ? { l: 0.84, c: 0.11 } : { l: 0.64, c: 0.14 };
  const brown = { l: dark ? 0.5 : 0.42, c: 0.05, h: 55 };
  const t = Math.min(1, Math.max(0, noise));
  const turn = ((brown.h - hue + 540) % 360) - 180;
  const h = (hue + turn * t + 360) % 360;
  const l = pastel.l + (brown.l - pastel.l) * t;
  const c = pastel.c + (brown.c - pastel.c) * t;
  return `oklch(${l.toFixed(3)} ${c.toFixed(3)} ${h.toFixed(1)})`;
}

/** The hue of the nth tapped module's lines: the golden angle apart, so neighbours differ. */
export function hueOf(index: number): number {
  return (160 + index * 137.508) % 360;
}

/** The levels worth a mark on a line, from the least sensitive, with the mark: more dots, more harm. */
export const levelMarks: Record<string, string> = { compromising: "●", classified: "●●", grave: "●●●" };

/**
 * Whether the graph is of an earlier text than the one there is now. One that doesn't load only because of how sensitive
 * its messages are has a graph of its own, which shows where they'd go.
 */
export function isStale(answer: GraphAnswer): boolean {
  return !answer.current && answer.builtFrom !== answer.version;
}

/** The name a person sees for a module: the one it was given with "as", or its verb and number. */
export function nameOf(module: GraphModule): string {
  return module.name ?? module.module;
}

function roleOf(module: GraphModule): Role {
  return (roles as string[]).includes(module.role) ? (module.role as Role) : "step";
}

function verbOf(module: GraphModule): string {
  const [only, ...others] = module.inflections;
  return only !== undefined && others.length === 0 && only !== module.verb ? `${module.verb}.${only}` : module.verb;
}

// Its parameters as written, with the value after the verb in short form where the server gives one (Q745).
function written(module: GraphModule): string {
  const parameters = module.parameters.map((p) => (p.name ? `${p.name}=${p.text}` : (module.summary ?? p.text)));
  const modifiers = module.modifiers.map((m) => (m.value !== undefined ? `@${m.name}=${m.value}` : `@${m.name}`));
  return [...parameters, ...modifiers].join(" ");
}

function shorten(text: string, length: number): string {
  return text.length <= length ? text : text.slice(0, length - 1) + "…";
}

// The types a link carries, without the errors every link can carry, unless errors are all it carries.
function typesOf(links: GraphLink[]): string {
  const types = new Set<string>();
  let undeclared = false;
  for (const link of links) {
    for (const type of link.types) types.add(type);
    undeclared ||= link.undeclared === true;
  }
  const named = [...types].filter((t) => t !== errorType);
  const shown = named.length > 0 ? named : types.has(errorType) ? [errorType] : [];
  if (undeclared) shown.push("…");
  return shown.join(" | ") || "Message";
}

/** What to draw for a pipeline's graph. */
export function drawingOf(graph: PipelineGraph): Drawing {
  const byKey = new Map(graph.modules.map((m) => [m.key, m]));
  const into = new Map<string, GraphLink[]>();
  const outOf = new Map<string, GraphLink[]>();
  for (const link of graph.links) {
    into.set(link.to, [...(into.get(link.to) ?? []), link]);
    outOf.set(link.from, [...(outOf.get(link.from) ?? []), link]);
  }

  // A line is part of a tree when it goes to the module indented under its start, or from a + line to the line it
  // feeds, which sits at the same indentation.
  const isTree = (link: GraphLink): boolean => {
    const from = byKey.get(link.from);
    const to = byKey.get(link.to);
    if (!from || !to) return false;
    return to.under === from.key || (from.feeder === true && to.under === from.under);
  };

  // Each tapped module gets a hue its Tap lines share, and they go browner the more Taps it has.
  const tapsOf = new Map<string, GraphLink[]>();
  for (const link of graph.links) {
    if (byKey.get(link.to)?.role === "tap" && !isTree(link)) tapsOf.set(link.from, [...(tapsOf.get(link.from) ?? []), link]);
  }
  const hues = new Map([...tapsOf.keys()].map((key, i) => [key, hueOf(i)]));
  // How many Taps of a link's kind, plain or @errors, its tapped module has.
  const ofKind = (link: GraphLink): number => (tapsOf.get(link.from) ?? []).filter((l) => (l.port === "errors") === (link.port === "errors")).length;
  const tapOf = (key: string): { hue: number; noise: number } | undefined => {
    for (const [tapped, links] of tapsOf) {
      const link = links.find((l) => l.to === key);
      if (link) return { hue: hues.get(tapped)!, noise: noiseOf(ofKind(link)) };
    }
    return undefined;
  };

  const boxes = graph.modules.map((module): Box => {
    const role = roleOf(module);
    const inbound = into.get(module.key) ?? [];
    const outbound = outOf.get(module.key) ?? [];
    const hover = [`${nameOf(module)}: ${verbOf(module)}${module.plugin ? ` from ${module.plugin}` : ""}`];
    hover.push(`${role[0].toUpperCase()}${role.slice(1)}. ${roleMeanings[role]}`);
    if (module.inflections.length > 1) hover.push(`Can be ${module.inflections.join(", ")}, depending on the message.`);
    for (const p of module.parameters) hover.push(p.name ? `${p.name} = ${p.text}` : p.text);
    for (const m of module.modifiers) hover.push(m.value !== undefined ? `@${m.name}=${m.value}` : `@${m.name}`);
    if (inbound.length > 0) hover.push(`Receives ${typesOf(inbound)}`);
    if (outbound.length > 0) hover.push(`Emits ${typesOf(outbound)}`);
    if (module.permissions?.length) hover.push(`Needs ${module.permissions.join(", ")}`);
    if (module.trust && module.trust.length === 0) hover.push("What it makes is trusted with nothing verified before it.");
    if (module.copyOf) hover.push(`A copy of ${nameOf(byKey.get(module.copyOf) ?? module)} that Distribute made.`);
    if (module.templates?.length) hover.push(`Made by the template ${module.templates[0].template}.`);
    if (module.include) hover.push(`Written in ${module.include.path}.`);
    hover.push("Click to go to its line.");
    return {
      key: module.key,
      role,
      title: module.name ?? verbOf(module),
      detail: shorten(module.name ? `${verbOf(module)} ${written(module)}`.trim() : written(module), detailLength),
      hover,
      span: module.span,
      copy: module.copyOf !== undefined,
      locked: (module.permissions?.length ?? 0) > 0,
      tap: tapOf(module.key),
    };
  });

  const stubs: Stub[] = [];
  for (const module of graph.modules) {
    const role = roleOf(module);
    if (role === "inlet") {
      const label = typesOf(outOf.get(module.key) ?? []);
      stubs.push({ key: `${module.key}<`, module: module.key, side: "in", label, hover: [`${label} comes in to ${nameOf(module)} from outside the pipeline.`] });
    } else if (role === "outlet") {
      const label = typesOf(into.get(module.key) ?? []);
      // A refused way that ends here is refused here. One that goes on, as below a Save that passes messages on, isn't.
      const refused = (outOf.get(module.key) ?? []).some((l) => l.refused) ? undefined : into.get(module.key)?.find((l) => l.refused)?.refused;
      const hover = refused ? [`${nameOf(module)} would refuse to let ${label} out of the pipeline.`, refused] : [`${nameOf(module)} sends ${label} out of the pipeline.`];
      stubs.push({ key: `${module.key}>`, module: module.key, side: "out", label: refused ? `⊘ ${label}` : label, hover, refused });
    }
  }

  // What a line says of how sensitive what it carries is: a mark from compromising up, and the whole story on hover.
  const marked = (link: GraphLink, line: Line): Line => {
    const mark = link.level === undefined ? undefined : levelMarks[link.level];
    const parts = [line.label, link.refused ? "⊘" : undefined, mark].filter((part) => part !== undefined);
    const hover = [...line.hover];
    if (link.level !== undefined) hover.push(`What it carries can be ${link.level}.`);
    if (link.refused) hover.push(`It's on its way to a line that would refuse it, so the pipeline can't load. ${link.refused}`);
    return { ...line, label: parts.length > 0 ? parts.join(" ") : undefined, hover, refused: link.refused };
  };

  const lineOf = (link: GraphLink): Line => {
    const from = byKey.get(link.from);
    const to = byKey.get(link.to);
    const errors = link.port === "errors";
    const carries = typesOf([link]);
    if (isTree(link)) {
      return { key: link.key, from: link.from, to: link.to, kind: "tree", errors, hover: [`${carries} from ${from ? nameOf(from) : link.from} to ${to ? nameOf(to) : link.to}`] };
    }
    if (to?.role === "tap") {
      return {
        key: link.key,
        from: link.from,
        to: link.to,
        kind: "tap",
        errors,
        label: errors ? "errors" : undefined,
        hover: [`${nameOf(to)} taps ${from ? nameOf(from) : link.from}${errors ? "'s errors" : ""}: ${carries}`],
        hue: hues.get(link.from) ?? hueOf(0),
        noise: noiseOf(ofKind(link)),
      };
    }
    return { key: link.key, from: link.from, to: link.to, kind: "other", errors, hover: [`${carries} from ${from ? nameOf(from) : link.from} to ${to ? nameOf(to) : link.to}`] };
  };
  const lines = graph.links.map((link) => marked(link, lineOf(link)));

  const advice: Advice[] = [];
  for (const [key, links] of tapsOf) {
    const module = byKey.get(key);
    const name = module ? nameOf(module) : key;
    for (const errors of [false, true]) {
      const count = links.filter((l) => (l.port === "errors") === errors).length;
      if (count <= 2) continue;
      const kind = errors ? "Taps with @errors" : "Taps";
      advice.push({
        module: key,
        text: `${name} has ${count} ${kind}, so their lines turn brown. Their branches could all sit under one Tap ${name}${errors ? " @errors" : ""}.`,
        hue: hues.get(key) ?? hueOf(0),
        noise: noiseOf(count),
      });
    }
  }

  const levels = Object.keys(levelMarks).filter((level) => graph.links.some((l) => l.level === level));
  return { boxes, stubs, lines, advice, levels, refused: lines.some((l) => l.refused !== undefined) };
}

/** The sizes the layout needs, in pixels, measured by whoever draws. */
export interface Measure {
  /** A box's title, in the bold font. */
  title(text: string): number;
  /** A box's detail, in the editor's font. */
  detail(text: string): number;
  /** A stub's or a line's label, in the small font. */
  label(text: string): number;
}

/** A box's size. */
export const boxSizes = { padX: 10, titleHeight: 22, detailHeight: 16, padBottom: 6, minWidth: 64 };
/** A stub's height; its width is its label's. */
export const stubHeight = 16;

/** An ELK node, as elkjs takes and gives it. */
export interface ElkNode {
  id: string;
  x?: number;
  y?: number;
  width?: number;
  height?: number;
  layoutOptions?: Record<string, string>;
  children?: ElkNode[];
  edges?: ElkEdge[];
  labels?: ElkLabel[];
}

/** An ELK edge. */
export interface ElkEdge {
  id: string;
  sources: string[];
  targets: string[];
  labels?: ElkLabel[];
  sections?: { startPoint: Point; endPoint: Point; bendPoints?: Point[] }[];
  layoutOptions?: Record<string, string>;
}

/** An ELK label. */
export interface ElkLabel {
  id?: string;
  text: string;
  x?: number;
  y?: number;
  width: number;
  height: number;
}

/** A point. */
export interface Point {
  x: number;
  y: number;
}

/** The size of a box with this title and detail. */
export function boxSize(box: Box, measure: Measure): { width: number; height: number } {
  const width = Math.max(measure.title(box.title) + (box.locked ? 14 : 0), box.detail ? measure.detail(box.detail) : 0) + boxSizes.padX * 2;
  const height = boxSizes.titleHeight + (box.detail ? boxSizes.detailHeight : 0) + boxSizes.padBottom;
  return { width: Math.ceil(Math.max(boxSizes.minWidth, width)), height };
}

/**
 * The graph for ELK's layered layout, left to right as indentation reads: trees in the order they're written, stubs as
 * small nodes beside their boxes, and every line routed at right angles around the boxes, with room between them.
 */
export function elkGraphOf(drawing: Drawing, measure: Measure): ElkNode {
  const children: ElkNode[] = [];
  for (const box of drawing.boxes) {
    const stubIn = drawing.stubs.find((s) => s.module === box.key && s.side === "in");
    const stubOut = drawing.stubs.find((s) => s.module === box.key && s.side === "out");
    if (stubIn) children.push({ id: stubIn.key, width: Math.ceil(measure.label(stubIn.label)) + 4, height: stubHeight });
    children.push({ id: box.key, ...boxSize(box, measure) });
    if (stubOut) children.push({ id: stubOut.key, width: Math.ceil(measure.label(stubOut.label)) + 4, height: stubHeight });
  }
  const edges: ElkEdge[] = drawing.lines.map((line) => ({
    id: line.key,
    sources: [line.from],
    targets: [line.to],
    labels: line.label ? [{ id: `${line.key}:label`, text: line.label, width: Math.ceil(measure.label(line.label)) + 4, height: 14 }] : undefined,
  }));
  for (const stub of drawing.stubs) {
    edges.push(stub.side === "in"
      ? { id: `${stub.key}:edge`, sources: [stub.key], targets: [stub.module] }
      : { id: `${stub.key}:edge`, sources: [stub.module], targets: [stub.key] });
  }
  return {
    id: "pipeline",
    layoutOptions: {
      "elk.algorithm": "layered",
      "elk.direction": "RIGHT",
      "elk.edgeRouting": "ORTHOGONAL",
      "elk.layered.considerModelOrder.strategy": "NODES_AND_EDGES",
      "elk.layered.considerModelOrder.components": "MODEL_ORDER",
      "elk.layered.nodePlacement.strategy": "BRANDES_KOEPF",
      "elk.layered.nodePlacement.bk.fixedAlignment": "RIGHTDOWN",
      "elk.layered.spacing.nodeNodeBetweenLayers": "56",
      "elk.layered.spacing.edgeNodeBetweenLayers": "22",
      "elk.layered.spacing.edgeEdgeBetweenLayers": "14",
      "elk.spacing.nodeNode": "22",
      "elk.spacing.edgeNode": "20",
      "elk.spacing.edgeEdge": "14",
      "elk.spacing.componentComponent": "36",
      "elk.separateConnectedComponents": "false",
      "elk.edgeLabels.placement": "CENTER",
      "elk.padding": "[top=24,left=24,bottom=24,right=24]",
    },
    children,
    edges,
  };
}

/**
 * An SVG path through points at right angles, its corners rounded with this radius, or less where a leg is too short.
 */
export function roundedPath(points: Point[], radius = 7): string {
  if (points.length === 0) return "";
  let d = `M${points[0].x},${points[0].y}`;
  for (let i = 1; i < points.length - 1; i++) {
    const [a, b, c] = [points[i - 1], points[i], points[i + 1]];
    const r = Math.min(radius, Math.hypot(b.x - a.x, b.y - a.y) / 2, Math.hypot(c.x - b.x, c.y - b.y) / 2);
    const into = towards(b, a, r);
    const out = towards(b, c, r);
    d += ` L${into.x},${into.y} Q${b.x},${b.y} ${out.x},${out.y}`;
  }
  const last = points[points.length - 1];
  return d + ` L${last.x},${last.y}`;
}

function towards(from: Point, to: Point, distance: number): Point {
  const length = Math.hypot(to.x - from.x, to.y - from.y) || 1;
  return { x: round(from.x + ((to.x - from.x) / length) * distance), y: round(from.y + ((to.y - from.y) / length) * distance) };
}

function round(n: number): number {
  return Math.round(n * 10) / 10;
}

/** The points of an edge ELK laid out, from start to end. */
export function pointsOf(edge: ElkEdge): Point[] {
  const section = edge.sections?.[0];
  return section ? [section.startPoint, ...(section.bendPoints ?? []), section.endPoint] : [];
}

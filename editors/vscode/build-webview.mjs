// Bundles the graph preview's page into out/webview, and copies its style sheet beside it, with elkjs's own bundle and
// licence unchanged: elkjs is under the EPL, so it's shipped as the file its authors made, not mixed into ours.
import { build } from "esbuild";
import { copyFile, mkdir } from "fs/promises";

await mkdir("out/webview", { recursive: true });
await build({
  entryPoints: ["src/webview/graph.ts"],
  bundle: true,
  format: "iife",
  target: "es2022",
  outfile: "out/webview/graph.js",
  minify: true,
  logLevel: "warning",
});
await copyFile("src/webview/graph.css", "out/webview/graph.css");
await copyFile("node_modules/elkjs/lib/elk.bundled.js", "out/webview/elk.bundled.js");
await copyFile("node_modules/elkjs/LICENSE.md", "out/webview/elk-LICENSE.md");

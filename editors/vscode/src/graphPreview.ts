// The pipeline graph preview: a webview beside a .meep file that draws its pipeline from meep lsp's meep/graph answer
// and redraws it on every change, as meep/graphChanged notifications come in.
import * as vscode from "vscode";
import { LanguageClient } from "vscode-languageclient/node";
import type { GraphAnswer, Span } from "./graphModel";

/** What the webview sends the extension. */
type FromWebview =
  | { type: "ready" }
  | { type: "reveal"; span: Span };

/** The previews open, one for each file. */
export class GraphPreviews implements vscode.Disposable {
  /** The webview's type, which VS Code uses to restore previews after a reload. */
  static readonly viewType = "meeplang.graph";

  private readonly previews = new Map<string, GraphPreview>();
  private readonly disposables: vscode.Disposable[] = [];

  constructor(private readonly context: vscode.ExtensionContext, private readonly client: () => LanguageClient | undefined) {
    this.disposables.push(
      vscode.commands.registerCommand("meeplang.showGraph", (uri?: vscode.Uri) => this.show(uri)),
      vscode.window.registerWebviewPanelSerializer(GraphPreviews.viewType, {
        deserializeWebviewPanel: async (panel, state: { uri?: string } | undefined) => {
          if (state?.uri) this.adopt(panel, vscode.Uri.parse(state.uri));
          else panel.dispose();
        },
      }),
      vscode.window.onDidChangeTextEditorSelection((event) => this.cursorMoved(event.textEditor)),
      vscode.window.onDidChangeActiveTextEditor((editor) => editor && this.cursorMoved(editor)),
      vscode.workspace.onDidOpenTextDocument((document) => this.previews.get(document.uri.toString())?.subscribe()),
      vscode.workspace.onDidCloseTextDocument((document) => this.previews.get(document.uri.toString())?.closed()),
    );
  }

  /** Called with each meep/graphChanged notification. */
  changed(answer: GraphAnswer): void {
    for (const preview of this.previews.values()) {
      if (preview.protocolUri === answer.uri) preview.show(answer);
    }
  }

  /** The graph a file's preview was last sent, if it has one open: for tests. */
  shown(uri: vscode.Uri): GraphAnswer | undefined {
    return this.previews.get(uri.toString())?.answer;
  }

  /** Shows the graph of a file, or of the active editor's, beside it. */
  async show(uri?: vscode.Uri): Promise<void> {
    const target = uri ?? vscode.window.activeTextEditor?.document.uri;
    if (!target) {
      void vscode.window.showInformationMessage("Open a .meep file to see its pipeline's graph.");
      return;
    }
    const existing = this.previews.get(target.toString());
    if (existing) {
      existing.panel.reveal(undefined, true);
      return;
    }
    const panel = vscode.window.createWebviewPanel(
      GraphPreviews.viewType,
      `Graph: ${target.path.split("/").pop()}`,
      { viewColumn: vscode.ViewColumn.Beside, preserveFocus: true },
      { enableScripts: true, retainContextWhenHidden: true, localResourceRoots: [this.media] },
    );
    this.adopt(panel, target);
  }

  private get media(): vscode.Uri {
    return vscode.Uri.joinPath(this.context.extensionUri, "out", "webview");
  }

  private adopt(panel: vscode.WebviewPanel, uri: vscode.Uri): void {
    panel.webview.options = { enableScripts: true, localResourceRoots: [this.media] };
    panel.iconPath = vscode.Uri.joinPath(this.context.extensionUri, "images", "graph.svg");
    const preview = new GraphPreview(panel, uri, this.client, this.media);
    this.previews.set(uri.toString(), preview);
    panel.onDidDispose(() => {
      preview.dispose();
      this.previews.delete(uri.toString());
    });
  }

  private cursorMoved(editor: vscode.TextEditor): void {
    const preview = this.previews.get(editor.document.uri.toString());
    if (!preview) return;
    // A file can include others, and a template's modules are written where the template is, so the cursor is
    // matched against spans by file as well as line.
    preview.post({ type: "cursor", file: editor.document.uri.fsPath, line: editor.selection.active.line + 1 });
  }

  dispose(): void {
    for (const preview of this.previews.values()) preview.panel.dispose();
    for (const disposable of this.disposables) disposable.dispose();
  }
}

/** One preview: a panel showing one file's graph. */
class GraphPreview {
  /** The graph it was last sent. */
  answer: GraphAnswer | undefined;
  private ready = false;
  private readonly waiting: unknown[] = [];

  constructor(
    readonly panel: vscode.WebviewPanel,
    private readonly uri: vscode.Uri,
    private readonly client: () => LanguageClient | undefined,
    media: vscode.Uri,
  ) {
    panel.webview.html = html(panel.webview, media, uri);
    panel.webview.onDidReceiveMessage((message: FromWebview) => this.received(message));
  }

  /** The file's URI as meep lsp knows it. */
  get protocolUri(): string {
    return this.client()?.code2ProtocolConverter.asUri(this.uri) ?? this.uri.toString();
  }

  /** Sends the webview a graph to draw. */
  show(answer: GraphAnswer): void {
    this.answer = answer;
    this.post({ type: "graph", answer });
  }

  /** Sends a message to the webview, or keeps it until the webview is ready. */
  post(message: unknown): void {
    if (this.ready) void this.panel.webview.postMessage(message);
    else this.waiting.push(message);
  }

  /** Asks meep lsp for the graph, and for every change to it from now on. */
  async subscribe(): Promise<void> {
    const client = this.client();
    if (!client?.isRunning()) {
      this.post({ type: "status", text: "meep lsp isn't running, so there's no graph to draw. Set meeplang.meepPath to the meep command." });
      return;
    }
    // meep lsp only knows files VS Code has opened; opening one sends it didOpen.
    await vscode.workspace.openTextDocument(this.uri);
    const answer = await client.sendRequest<GraphAnswer | null>("meep/graph", { textDocument: { uri: this.protocolUri }, subscribe: true });
    if (answer) this.show(answer);
  }

  /** The file was closed, so meep lsp has forgotten it. */
  closed(): void {
    this.post({ type: "status", text: "The file was closed. Open it again to see its graph change as you edit." });
  }

  private async received(message: FromWebview): Promise<void> {
    if (message.type === "ready") {
      this.ready = true;
      for (const waiting of this.waiting.splice(0)) void this.panel.webview.postMessage(waiting);
      await this.subscribe();
      const editor = vscode.window.visibleTextEditors.find((e) => e.document.uri.toString() === this.uri.toString());
      if (editor) this.post({ type: "cursor", file: editor.document.uri.fsPath, line: editor.selection.active.line + 1 });
    } else if (message.type === "reveal") {
      await reveal(message.span, this.uri);
    }
  }

  dispose(): void {
    const client = this.client();
    if (client?.isRunning()) {
      void client.sendRequest("meep/graph", { textDocument: { uri: this.protocolUri }, subscribe: false }).catch(() => undefined);
    }
  }
}

// Puts the cursor where a module is written, in the editor the file is already open in if it is.
async function reveal(span: Span, uri: vscode.Uri): Promise<void> {
  const file = vscode.Uri.file(span.file);
  const open = vscode.window.visibleTextEditors.find((e) => e.document.uri.fsPath === file.fsPath)
    ?? vscode.window.visibleTextEditors.find((e) => e.document.uri.toString() === uri.toString());
  const start = new vscode.Position(span.startLine - 1, span.startColumn - 1);
  const document = await vscode.workspace.openTextDocument(file);
  const editor = await vscode.window.showTextDocument(document, { viewColumn: open?.viewColumn ?? vscode.ViewColumn.One });
  editor.selection = new vscode.Selection(start, start);
  editor.revealRange(new vscode.Range(start, start), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
}

function html(webview: vscode.Webview, media: vscode.Uri, uri: vscode.Uri): string {
  const nonce = Array.from({ length: 32 }, () => Math.floor(Math.random() * 36).toString(36)).join("");
  const elk = webview.asWebviewUri(vscode.Uri.joinPath(media, "elk.bundled.js"));
  const script = webview.asWebviewUri(vscode.Uri.joinPath(media, "graph.js"));
  const style = webview.asWebviewUri(vscode.Uri.joinPath(media, "graph.css"));
  return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource}; script-src 'nonce-${nonce}'; font-src ${webview.cspSource};">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="stylesheet" href="${style}">
<title>Pipeline graph</title>
</head>
<body data-uri="${escape(uri.toString())}">
<script nonce="${nonce}" src="${elk}"></script>
<script nonce="${nonce}" src="${script}"></script>
</body>
</html>`;
}

function escape(text: string): string {
  return text.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;");
}

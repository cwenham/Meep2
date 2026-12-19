import * as vscode from "vscode";
import { LanguageClient, LanguageClientOptions, ServerOptions } from "vscode-languageclient/node";
import { GraphPreviews } from "./graphPreview";
import type { GraphAnswer } from "./graphModel";

let client: LanguageClient | undefined;

// Starts meep lsp for .meep files, so the editor shows the mistakes meep run would find, as you type, and offers a
// preview of each file's pipeline as a graph.
export async function activate(context: vscode.ExtensionContext): Promise<{ previews: GraphPreviews }> {
  const meep = vscode.workspace.getConfiguration("meeplang").get<string>("meepPath") || "meep";
  const server: ServerOptions = { command: meep, args: ["lsp"] };
  const options: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "meeplang" }],
  };
  client = new LanguageClient("meeplang", "Meeplang", server, options);
  const previews = new GraphPreviews(context, () => client);
  context.subscriptions.push(previews);
  try {
    await client.start();
    context.subscriptions.push(client.onNotification("meep/graphChanged", (answer: GraphAnswer) => previews.changed(answer)));
  } catch (error) {
    void vscode.window.showWarningMessage(
      `Meeplang couldn't start "${meep} lsp": ${error}. Set meeplang.meepPath to the meep command.`);
  }
  return { previews };
}

// Stops the server, if it started: a client that never started can't be stopped.
export async function deactivate(): Promise<void> {
  if (client?.isRunning()) await client.stop();
}

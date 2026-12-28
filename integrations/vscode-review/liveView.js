const vscode = require("vscode");
const fs = require("fs/promises");
const fsSync = require("fs");
const os = require("os");
const path = require("path");
const { isWorkspaceOpen } = require("./workspaceSupport");
const { LIVE_FILE, applyLiveEdit } = require("./liveEditSupport");

const SCHEME = "noah-live";

/**
 * Shows files while Noah writes them. The text arrives in a read-only editor, so a
 * half-written file is never saved, and the real file takes its place once it is on disk.
 */
function startLiveView(context) {
  const texts = new Map();
  const changed = new vscode.EventEmitter();
  const highlight = vscode.window.createTextEditorDecorationType({
    isWholeLine: true,
    backgroundColor: new vscode.ThemeColor("diffEditor.insertedLineBackground"),
  });
  let current = null;

  const isLive = (document) => document.uri.scheme === SCHEME;
  const liveTabs = () => vscode.window.tabGroups.all.flatMap(group => group.tabs)
    .filter(tab => tab.input instanceof vscode.TabInputText && tab.input.uri.scheme === SCHEME);
  const liveEditor = () => current && vscode.window.visibleTextEditors
    .find(editor => editor.document.uri.toString() === current.uri.toString());
  // Switching away from unsaved typing would be worse than missing a preview.
  const userIsTyping = () => {
    const document = vscode.window.activeTextEditor?.document;
    return Boolean(document && document.isDirty);
  };

  const closeLiveTabs = async () => {
    const tabs = liveTabs();
    if (tabs.length > 0) await vscode.window.tabGroups.close(tabs, true);
    texts.clear();
  };

  const follow = () => {
    const editor = liveEditor();
    if (!editor || current.line === null) return;
    const line = Math.min(current.line, editor.document.lineCount - 1);
    editor.setDecorations(highlight, current.firstLine === null
      ? []
      : [new vscode.Range(Math.min(current.firstLine, line), 0, line, 0)]);
    if (current.following)
      editor.revealRange(new vscode.Range(line, 0, line, 0), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
  };

  const showWriting = async (source, edit) => {
    const key = `${source}:${edit.change}:${edit.path}`;
    const isNew = current?.key !== key;
    if (isNew) {
      if (current && current.path !== edit.path) await closeLiveTabs();
      const original = edit.tool === "fs_edit"
        ? (await fs.readFile(edit.path, "utf8").catch(() => "")).replace(/^\uFEFF/, "")
        : "";
      current = {
        key, source, original, path: edit.path, following: true, hidden: userIsTyping(),
        uri: vscode.Uri.file(edit.path).with({ scheme: SCHEME }),
      };
    }
    if (current.hidden) return;

    Object.assign(current, applyLiveEdit(current.original, edit));
    texts.set(current.uri.toString(), current.text);
    vscode.window.setStatusBarMessage(`$(edit) Noah is writing ${path.basename(edit.path)}`, 3000);
    changed.fire(current.uri);
    if (isNew) {
      const document = await vscode.workspace.openTextDocument(current.uri);
      await vscode.window.showTextDocument(document, { preview: true, preserveFocus: true });
    }
    follow();
  };

  /** Swaps the preview for the real file. After a change that failed, that is the file as it was. */
  const showRealFile = async (source, edit) => {
    const shown = current?.source === source && current.path === edit.path ? current : null;
    const tab = shown && liveTabs().find(item => item.input.uri.toString() === shown.uri.toString());
    // Closing the preview, or opening something else over it, means "not now".
    const wanted = shown ? Boolean(tab) : !userIsTyping();
    if (wanted) {
      const view = liveEditor()?.visibleRanges[0];
      const document = await vscode.workspace.openTextDocument(vscode.Uri.file(edit.path));
      const editor = await vscode.window.showTextDocument(document, {
        preview: true, preserveFocus: true, viewColumn: tab ? tab.group.viewColumn : undefined,
      });
      if (view) editor.revealRange(view, vscode.TextEditorRevealType.AtTop);
      else if (edit.line)
        editor.revealRange(new vscode.Range(edit.line - 1, 0, edit.line - 1, 0), vscode.TextEditorRevealType.InCenter);
    }
    await closeLiveTabs();
    current = null;
  };

  const handle = async (directory, fileName) => {
    let edit;
    try {
      edit = JSON.parse(await fs.readFile(path.join(directory, fileName), "utf8"));
    } catch (error) {
      // Noah removes its file when it closes.
      if (error?.code !== "ENOENT") return;
      edit = { state: "cancelled" };
    }

    if (edit.state === "cancelled") {
      if (current?.source !== fileName) return;
      if (fsSync.existsSync(current.path)) await showRealFile(fileName, { path: current.path });
      await closeLiveTabs();
      current = null;
      return;
    }
    if (!vscode.workspace.getConfiguration("noahReview").get("followEdits", true)) return;
    if (typeof edit.workspace !== "string" || typeof edit.path !== "string" || !path.isAbsolute(edit.path)) return;
    if (!isWorkspaceOpen(edit.workspace)) return;
    if (edit.state === "writing") await showWriting(fileName, edit);
    else if (edit.state === "saved") await showRealFile(fileName, edit);
  };

  // One at a time, and only the newest state of each file matters.
  const waiting = new Map();
  let busy = false;
  const enqueue = async (directory, fileName) => {
    waiting.set(fileName, directory);
    if (busy) return;
    busy = true;
    try {
      while (waiting.size > 0) {
        const [name, folder] = waiting.entries().next().value;
        waiting.delete(name);
        try {
          await handle(folder, name);
        } catch (error) {
          console.error(`Noah live view: ${error.message}`);
        }
      }
    } finally {
      busy = false;
    }
  };

  context.subscriptions.push(
    changed,
    highlight,
    vscode.workspace.registerTextDocumentContentProvider(SCHEME, {
      onDidChange: changed.event,
      provideTextDocumentContent: uri => texts.get(uri.toString()) || "",
    }),
    vscode.workspace.onDidChangeTextDocument(event => {
      if (isLive(event.document)) follow();
    }),
    vscode.window.onDidChangeTextEditorSelection(event => {
      // Clicking or moving around in the preview stops it scrolling until the next file.
      if (current && isLive(event.textEditor.document)
        && (event.kind === vscode.TextEditorSelectionChangeKind.Mouse
          || event.kind === vscode.TextEditorSelectionChangeKind.Keyboard)) current.following = false;
    })
  );

  const directory = path.join(os.tmpdir(), "noah-vscode-bridge");
  const legacy = path.join(os.tmpdir(), "irl-vscode-bridge");
  for (const folder of [directory, legacy]) {
    fsSync.mkdirSync(folder, { recursive: true });
    const watcher = fsSync.watch(folder, (_, fileName) => {
      if (fileName && LIVE_FILE.test(fileName.toString())) enqueue(folder, fileName.toString());
    });
    context.subscriptions.push({ dispose: () => watcher.close() });
  }
  closeLiveTabs().catch(() => {}); // Left over from before a restart.
}

module.exports = { startLiveView };

const vscode = require("vscode");
const fs = require("fs/promises");
const fsSync = require("fs");
const os = require("os");
const path = require("path");
const { containsMermaid, isAutomaticPreviewPath } = require("./previewSupport");
const { createChangeSignalPayload } = require("./changeSupport");
const { belongsToWorkspace, formatTestResult } = require("./testResultSupport");
const { startLiveView } = require("./liveView");
const { isWorkspaceOpen } = require("./workspaceSupport");

function activate(context) {
  const statusBarItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
  statusBarItem.command = "noahReview.notifyChanges";
  statusBarItem.text = "$(sync) Noah: Sync Changes";
  statusBarItem.tooltip = "Notify Noah of workspace changes";
  statusBarItem.show();

  context.subscriptions.push(
    statusBarItem,
    vscode.commands.registerCommand("noahReview.accept", (resource) => decide("accept", resource)),
    vscode.commands.registerCommand("noahReview.reject", (resource) => decide("reject", resource)),
    vscode.commands.registerCommand("noahReview.previewMermaid", (resource) => previewMermaid(resource, true)),
    vscode.commands.registerCommand("noahReview.notifyChanges", () => notifyChanges()),
    vscode.commands.registerCommand("irlReview.accept", (resource) => decide("accept", resource)),
    vscode.commands.registerCommand("irlReview.reject", (resource) => decide("reject", resource)),
    vscode.commands.registerCommand("irlReview.previewMermaid", (resource) => previewMermaid(resource, true)),
    vscode.commands.registerCommand("irlReview.notifyChanges", () => notifyChanges()),
    vscode.window.onDidChangeActiveTextEditor(editor => {
      if (editor) previewMermaid(editor.document.uri, false);
    }),
    vscode.workspace.onDidCloseTextDocument(document => {
      previewedMermaidDocuments.delete(document.uri.toString());
    })
  );
  startHandshakeListener(context);
  startTestResultListener(context);
  startLiveView(context);
  if (vscode.window.activeTextEditor)
    previewMermaid(vscode.window.activeTextEditor.document.uri, false);
}

function startTestResultListener(context) {
  const output = vscode.window.createOutputChannel("Noah AL Tests");
  const controller = vscode.tests.createTestController("noah-al-validation", "Noah AL Validation");
  context.subscriptions.push(output, controller);
  const dirs = [
    path.join(os.tmpdir(), "noah-vscode-bridge"),
    path.join(os.tmpdir(), "irl-vscode-bridge"),
  ];

  const publish = async (directory, fileName) => {
    if (!/^test-result-[a-f0-9]{32}\.json$/.test(fileName)) return;
    const resultPath = path.join(directory, fileName);
    try {
      const payload = JSON.parse(await fs.readFile(resultPath, "utf8"));
      const workspaces = (vscode.workspace.workspaceFolders || []).map(folder => folder.uri.fsPath);
      if (!belongsToWorkspace(payload, workspaces)) return;

      const formatted = formatTestResult(payload);
      output.appendLine(formatted);
      output.appendLine("");
      const uri = payload.project ? vscode.Uri.file(payload.project) : undefined;
      const item = controller.createTestItem(payload.runId || payload.token, payload.description || "Business Central AL tests", uri);
      controller.items.add(item);
      const run = controller.createTestRun(new vscode.TestRunRequest([item]), payload.description, true);
      run.started(item);
      run.appendOutput(formatted.replace(/\r?\n/g, "\r\n"), undefined, item);
      if (payload.succeeded) run.passed(item);
      else run.failed(item, new vscode.TestMessage(payload.stderr || payload.stdout || "AL tests failed."));
      run.end();

      const binding = payload.sourceBindingVerified ? "current source verified" : "deployment not source-bound";
      vscode.window.setStatusBarMessage(
        `${payload.succeeded ? "$(check)" : "$(error)"} Noah AL tests: ${payload.succeeded ? "passed" : "failed"} (${binding})`,
        8000);
      await fs.unlink(resultPath);
    } catch (error) {
      if (error?.code !== "ENOENT") output.appendLine(`Could not read Noah AL test result: ${error.message}`);
    }
  };

  for (const directory of dirs) {
    fsSync.mkdirSync(directory, { recursive: true });
    fs.readdir(directory).then(files => files.forEach(file => publish(directory, file))).catch(() => {});
    const watcher = fsSync.watch(directory, (_, fileName) => {
      if (fileName) publish(directory, fileName.toString());
    });
    context.subscriptions.push({ dispose: () => watcher.close() });
  }
}

const previewedMermaidDocuments = new Set();

async function previewMermaid(resource, showErrors) {
  const uri = resource && resource.scheme
    ? resource
    : vscode.window.activeTextEditor?.document.uri;
  if (!uri || uri.scheme !== "file" || path.extname(uri.fsPath).toLowerCase() !== ".md") return;

  if (!isAutomaticPreviewPath(uri.fsPath) && !showErrors) return;

  try {
    const document = await vscode.workspace.openTextDocument(uri);
    if (!containsMermaid(document.getText())) {
      if (showErrors) await vscode.window.showInformationMessage("Noah Review: this document has no Mermaid diagram.");
      return;
    }

    const key = uri.toString();
    if (!showErrors && previewedMermaidDocuments.has(key)) return;
    previewedMermaidDocuments.add(key);
    await new Promise(resolve => setTimeout(resolve, 200));
    await vscode.commands.executeCommand("markdown.showPreviewToSide", uri);
  } catch (error) {
    previewedMermaidDocuments.delete(uri.toString());
    if (showErrors)
      await vscode.window.showErrorMessage(`Noah Mermaid preview failed: ${error.message}`);
  }
}

function startHandshakeListener(context) {
  const dirs = [
    path.join(os.tmpdir(), "noah-vscode-bridge"),
    path.join(os.tmpdir(), "irl-vscode-bridge"),
  ];

  for (const directory of dirs) {
    fsSync.mkdirSync(directory, { recursive: true });

    const acknowledge = async (fileName) => {
      if (!/^[a-f0-9]{32}\.request$/.test(fileName)) return;
      const token = fileName.slice(0, -".request".length);
      const answers = [path.join(directory, `${token}.open`), path.join(directory, `${token}.connected`)];
      try {
        const { workspace } = await readRequest(path.join(directory, fileName));
        // Written first, so it is there by the time Noah sees the answer below.
        if (typeof workspace === "string" && isWorkspaceOpen(workspace)) await fs.writeFile(answers[0], "open", "utf8");
        await fs.writeFile(answers[1], "connected; workspace checked", "utf8");
        // Noah clears these up, but may have moved on before this window answered.
        setTimeout(() => answers.forEach(answer => fs.unlink(answer).catch(() => {})), 5000);
      } catch (error) {
        await vscode.window.showErrorMessage(`Noah Review connection failed: ${error.message}`);
      }
    };

    fs.readdir(directory).then(files => files.forEach(acknowledge)).catch(() => {});
    const watcher = fsSync.watch(directory, (_, fileName) => {
      if (fileName) acknowledge(fileName.toString());
    });
    context.subscriptions.push({ dispose: () => watcher.close() });
  }
}

/** Older versions of Noah send plain text instead of the folder they work in. */
async function readRequest(file) {
  try {
    return JSON.parse(await fs.readFile(file, "utf8")) || {};
  } catch {
    return {};
  }
}

async function decide(decision, resource) {
  const uri = resource && resource.scheme
    ? resource
    : vscode.window.activeTextEditor?.document.uri;

  if (!uri || uri.scheme !== "file") {
    await vscode.window.showErrorMessage("Noah Review: no review file is active.");
    return;
  }

  const reviewDirectory = path.dirname(uri.fsPath);
  const baseName = path.basename(reviewDirectory);
  if (!baseName.startsWith("noah-vscode-review-") && !baseName.startsWith("irl-vscode-review-")) {
    await vscode.window.showErrorMessage("Noah Review: this editor is not a Noah review diff.");
    return;
  }

  try {
    await fs.writeFile(path.join(reviewDirectory, ".noah-decision"), decision, "utf8");
    await fs.writeFile(path.join(reviewDirectory, ".irl-decision"), decision, "utf8");
    await vscode.commands.executeCommand("workbench.action.closeActiveEditor");
  } catch (error) {
    await vscode.window.showErrorMessage(`Noah Review: ${error.message}`);
  }
}

async function notifyChanges() {
  const dirs = [
    path.join(os.tmpdir(), "noah-vscode-bridge"),
    path.join(os.tmpdir(), "irl-vscode-bridge"),
  ];

  const activeEditor = vscode.window.activeTextEditor;
  const activeFilePath = activeEditor?.document?.uri?.scheme === "file"
    ? activeEditor.document.uri.fsPath
    : null;

  const workspaceFolder = activeFilePath
    ? vscode.workspace.getWorkspaceFolder(activeEditor.document.uri)
    : vscode.workspace.workspaceFolders?.[0];

  const workspacePath = workspaceFolder ? workspaceFolder.uri.fsPath : null;
  const payload = createChangeSignalPayload(workspacePath, activeFilePath);

  for (const directory of dirs) {
    try {
      await fs.mkdir(directory, { recursive: true });
      const signalFile = path.join(directory, `signal-${payload.token}.json`);
      await fs.writeFile(signalFile, JSON.stringify(payload, null, 2), "utf8");
    } catch {
      // Best effort
    }
  }

  const targetMsg = payload.activeFile ? ` (${payload.activeFile})` : "";
  vscode.window.setStatusBarMessage(`$(check) Noah notified of changes${targetMsg}`, 4000);
}

function deactivate() {}

module.exports = { activate, deactivate };

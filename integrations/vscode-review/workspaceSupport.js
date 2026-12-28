const vscode = require("vscode");
const fs = require("fs");
const { belongsToWorkspace } = require("./testResultSupport");

function realPath(value) {
  try {
    return fs.realpathSync.native(value);
  } catch {
    return value;
  }
}

/** Whether this window has the given folder open. */
function isWorkspaceOpen(workspace) {
  const folders = (vscode.workspace.workspaceFolders || []).map(folder => realPath(folder.uri.fsPath));
  return belongsToWorkspace({ workspace: realPath(workspace) }, folders);
}

module.exports = { isWorkspaceOpen };

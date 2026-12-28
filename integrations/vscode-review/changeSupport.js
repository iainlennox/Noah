const path = require("path");
const crypto = require("crypto");

function createChangeSignalPayload(workspacePath, activeFilePath) {
  let relativeFile = null;
  if (activeFilePath && workspacePath) {
    const normActive = path.resolve(activeFilePath);
    const normWorkspace = path.resolve(workspacePath);
    if (normActive === normWorkspace || normActive.startsWith(normWorkspace + path.sep)) {
      relativeFile = path.relative(normWorkspace, normActive).replace(/\\/g, "/");
    } else {
      relativeFile = path.basename(activeFilePath);
    }
  } else if (activeFilePath) {
    relativeFile = path.basename(activeFilePath);
  }

  return {
    token: crypto.randomBytes(16).toString("hex"),
    type: "workspace_changes",
    workspace: workspacePath ? path.resolve(workspacePath).replace(/\\/g, "/") : null,
    activeFile: relativeFile,
    timestamp: new Date().toISOString(),
  };
}

module.exports = { createChangeSignalPayload };

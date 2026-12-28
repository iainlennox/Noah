const path = require("path");

function normalizePath(value) {
  return value ? path.resolve(value).replace(/\\/g, "/").replace(/\/$/, "") : null;
}

function belongsToWorkspace(payload, workspacePaths) {
  const expected = normalizePath(payload?.workspace);
  if (!expected) return true;
  return workspacePaths.map(normalizePath).some(workspace =>
    workspace === expected || expected.startsWith(`${workspace}/`) || workspace.startsWith(`${expected}/`));
}

function formatTestResult(payload) {
  const lines = [
    `[${payload.completedAt || new Date().toISOString()}] ${payload.description || "Business Central AL tests"}`,
    `Target: ${payload.target || "not reported"}`,
    `Outcome: ${payload.succeeded ? "PASSED" : "FAILED"}`,
    `Current-source binding: ${payload.sourceBindingVerified ? "verified" : "not verified"}`,
  ];
  if (payload.exitCode !== undefined && payload.exitCode !== null) lines.push(`Exit code: ${payload.exitCode}`);
  if (payload.timedOut) lines.push("Timed out: yes");
  if (payload.stdout) lines.push("", payload.stdout);
  if (payload.stderr) lines.push("", "Errors:", payload.stderr);
  return lines.join("\n");
}

module.exports = { belongsToWorkspace, formatTestResult, normalizePath };

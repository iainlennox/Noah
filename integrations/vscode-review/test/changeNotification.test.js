const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("path");
const { createChangeSignalPayload } = require("../changeSupport");

test("creates payload with relative path when active file is inside workspace", () => {
  const workspace = "/workspace/my-al-app";
  const activeFile = "/workspace/my-al-app/src/codeunits/Posting.al";
  const payload = createChangeSignalPayload(workspace, activeFile);

  assert.equal(payload.type, "workspace_changes");
  assert.equal(payload.activeFile, "src/codeunits/Posting.al");
  assert.equal(typeof payload.token, "string");
  assert.ok(payload.token.length >= 16);
  assert.ok(payload.timestamp);
  assert.equal(payload.workspace, path.resolve(workspace).replace(/\\/g, "/"));
});

test("falls back to file basename when active file is outside workspace", () => {
  const workspace = "/workspace/my-al-app";
  const activeFile = "/tmp/other/Outside.al";
  const payload = createChangeSignalPayload(workspace, activeFile);

  assert.equal(payload.activeFile, "Outside.al");
  assert.equal(payload.workspace, path.resolve(workspace).replace(/\\/g, "/"));
});

test("handles null active file gracefully", () => {
  const workspace = "/workspace/my-al-app";
  const payload = createChangeSignalPayload(workspace, null);

  assert.equal(payload.activeFile, null);
  assert.equal(payload.workspace, path.resolve(workspace).replace(/\\/g, "/"));
});

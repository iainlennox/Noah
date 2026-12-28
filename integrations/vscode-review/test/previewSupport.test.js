const test = require("node:test");
const assert = require("node:assert/strict");
const { containsMermaid, isAutomaticPreviewPath } = require("../previewSupport");

test("detects backtick and tilde Mermaid fences", () => {
  assert.equal(containsMermaid("# Flow\n\n```mermaid\nflowchart LR\n```"), true);
  assert.equal(containsMermaid("~~~mermaid\nsequenceDiagram\n~~~"), true);
  assert.equal(containsMermaid("```csharp\nvar mermaid = true;\n```"), false);
});

test("automatically previews review candidates", () => {
  assert.equal(isAutomaticPreviewPath("/tmp/noah-vscode-review-123/after-guide.md"), true);
  assert.equal(isAutomaticPreviewPath("C:\\Temp\\noah-vscode-review-123\\after-guide.md"), true);
  assert.equal(isAutomaticPreviewPath("/tmp/noah-vscode-review-123/before-guide.md"), false);
  assert.equal(isAutomaticPreviewPath("/tmp/irl-vscode-review-123/after-guide.md"), true);
  assert.equal(isAutomaticPreviewPath("/tmp/irl-vscode-review-123/before-guide.md"), false);
});

test("automatically previews Business Central specifications only", () => {
  assert.equal(isAutomaticPreviewPath("/work/project/Docs/extension-spec.md"), true);
  assert.equal(isAutomaticPreviewPath("/work/project/Docs/implementation-plan.md"), false);
  assert.equal(isAutomaticPreviewPath("/work/project/Docs/extension-spec.txt"), false);
});

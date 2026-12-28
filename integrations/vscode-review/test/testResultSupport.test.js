const test = require("node:test");
const assert = require("node:assert/strict");
const { belongsToWorkspace, formatTestResult } = require("../testResultSupport");

test("matches test results to the active workspace", () => {
  assert.equal(belongsToWorkspace({ workspace: "/work/app" }, ["/work/app"]), true);
  assert.equal(belongsToWorkspace({ workspace: "/work/app" }, ["/work/other"]), false);
  assert.equal(belongsToWorkspace({ workspace: "/work" }, ["/work/app"]), true);
});

test("formats AL test outcome and source binding", () => {
  const text = formatTestResult({
    completedAt: "2026-09-19T12:00:00Z",
    description: "Posting regression",
    target: "Sandbox (Sandbox)",
    succeeded: false,
    sourceBindingVerified: true,
    exitCode: 1,
    stdout: "1 failed",
    stderr: "Assertion failed",
  });

  assert.match(text, /Posting regression/);
  assert.match(text, /FAILED/);
  assert.match(text, /Current-source binding: verified/);
  assert.match(text, /Assertion failed/);
});

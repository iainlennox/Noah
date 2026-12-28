const test = require("node:test");
const assert = require("node:assert/strict");
const { LIVE_FILE, applyLiveEdit } = require("../liveEditSupport");

test("a whole file shows what has arrived and follows its last line", () => {
  assert.deepEqual(applyLiveEdit("old", { tool: "fs_write", content: "a\nb\nc" }), { text: "a\nb\nc", firstLine: null, line: 2 });
});

test("an edit shows the file unchanged until its place is known", () => {
  assert.deepEqual(applyLiveEdit("a\nb\n", { tool: "fs_edit" }), { text: "a\nb\n", firstLine: null, line: null });
  assert.equal(applyLiveEdit("a\nb\n", { tool: "fs_edit", oldText: "missing" }).text, "a\nb\n");
  assert.deepEqual(applyLiveEdit("a\nb\nc\n", { tool: "fs_edit", oldText: "b" }), { text: "a\nb\nc\n", firstLine: 1, line: 1 });
});

test("an edit replaces the old text with what has arrived so far", () => {
  assert.deepEqual(applyLiveEdit("a\nb\nc\n", { tool: "fs_edit", oldText: "b", newText: "x\ny" }),
    { text: "a\nx\ny\nc\n", firstLine: 1, line: 2 });
});

test("an edit finds its place in a file with Windows line endings", () => {
  assert.deepEqual(applyLiveEdit("a\r\nb\r\nc", { tool: "fs_edit", oldText: "a\nb", newText: "" }), { text: "\r\nc", firstLine: 0, line: 0 });
});

test("only Noah's own live files are read", () => {
  assert.ok(LIVE_FILE.test(`live-${"a".repeat(32)}.json`));
  assert.ok(!LIVE_FILE.test(`live-${"a".repeat(32)}.json.partial`));
  assert.ok(!LIVE_FILE.test("live-../x.json"));
});

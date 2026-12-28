const LIVE_FILE = /^live-[a-f0-9]{32}\.json$/;

function lineAt(text, index) {
  let line = 0;
  for (let i = text.indexOf("\n"); i >= 0 && i < index; i = text.indexOf("\n", i + 1)) line++;
  return line;
}

/**
 * Works out what to show for a change that is still arriving.
 * `line` is where the writing has got to and `firstLine` where the changed part starts;
 * both count from zero, and are null while the place is not known yet.
 */
function applyLiveEdit(original, edit) {
  if (edit.tool === "fs_write") {
    const text = edit.content || "";
    return { text, firstLine: null, line: lineAt(text, text.length) };
  }

  const unchanged = { text: original, firstLine: null, line: null };
  if (!edit.oldText) return unchanged;
  let oldText = edit.oldText;
  let start = original.indexOf(oldText);
  if (start < 0 && original.includes("\r\n")) {
    oldText = oldText.replace(/\r?\n/g, "\r\n");
    start = original.indexOf(oldText);
  }
  if (start < 0) return unchanged;

  const firstLine = lineAt(original, start);
  if (typeof edit.newText !== "string") return { text: original, firstLine, line: lineAt(original, start + oldText.length) };
  const written = original.slice(0, start) + edit.newText;
  return { text: written + original.slice(start + oldText.length), firstLine, line: lineAt(written, written.length) };
}

module.exports = { LIVE_FILE, applyLiveEdit };

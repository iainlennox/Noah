const path = require("path");

function containsMermaid(markdown) {
  return /^\s*(?:```|~~~)mermaid\b/im.test(markdown);
}

function isAutomaticPreviewPath(filePath) {
  const normalized = filePath.replaceAll("\\", "/");
  if (path.posix.extname(normalized).toLowerCase() !== ".md") return false;
  const directory = path.posix.dirname(normalized);
  const baseDir = path.posix.basename(directory);
  const isReview = (baseDir.startsWith("noah-vscode-review-") || baseDir.startsWith("irl-vscode-review-"))
    && path.posix.basename(normalized).startsWith("after-");
  return isReview || normalized.endsWith("/Docs/extension-spec.md");
}

module.exports = { containsMermaid, isAutomaticPreviewPath };

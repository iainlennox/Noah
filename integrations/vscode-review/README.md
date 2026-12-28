# Noah Review for VS Code

Adds **Accept Noah Change** and **Reject Noah Change** actions to diff editors
opened by the Noah harness `vscode_review` tool.

The extension also watches the local Noah bridge for Business Central `al_test`
results. Matching workspace runs appear in the **Noah AL Validation** Test Explorer
controller and the **Noah AL Tests** output channel, including whether the deployed
packages were proven to match the current source.

Markdown changes containing fenced `mermaid` blocks automatically open in
VS Code's built-in Markdown preview beside the source diff. The same behaviour
applies to `Docs/extension-spec.md` during Business Central specification review.
Use **Preview Noah Mermaid Diagram** from the editor toolbar or Command Palette
to reopen a preview manually.

Save any edits to the right-hand `after-*` file before accepting. Either action
records the decision for the waiting harness and closes the diff editor. Closing
the editor yourself leaves the decision to the harness terminal.

When Noah starts in TUI mode, it sends a silent local one-time handshake through
this extension and reports whether the VS Code review connection is available.
The handshake does not show a URI confirmation popup. When no window has the
project open, Noah asks whether to open it and never does so without a yes.

## Watching files as they are written

While Noah writes or edits a file with `fs_write` or `fs_edit`, the file opens in
VS Code and the text appears as the model produces it. The preview is read-only and
nothing is saved from it; once Noah has saved the file, the real one takes its place.

- VS Code must have the project folder that Noah is working in open.
- The keyboard stays where it was, and Noah does not switch away from a file with
  unsaved changes.
- Click in the preview to stop it scrolling. Close it to stop following that file.
- Files changed by shell commands are not shown.
- Turn it off with the `noahReview.followEdits` setting.

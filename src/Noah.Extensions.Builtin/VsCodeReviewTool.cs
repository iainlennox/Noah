using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin;

/// <summary>
/// Presents proposed whole-file content in VS Code's diff editor and applies the
/// reviewed right-hand side only after explicit confirmation in the active UI.
/// </summary>
public sealed class VsCodeReviewTool : ITool
{
    private readonly EditorLauncher _launchEditor;

    internal delegate Task<EditorLaunchResult> EditorLauncher(ProcessStartInfo startInfo, CancellationToken ct);

    internal readonly record struct EditorLaunchResult(int ExitCode, string StandardError);

    public VsCodeReviewTool() : this(LaunchEditorAsync)
    {
    }

    internal VsCodeReviewTool(EditorLauncher launchEditor)
    {
        _launchEditor = launchEditor;
    }

    public ToolSchema Schema { get; } = new(
        "vscode_review",
        "Opens a proposed whole-file change as a VS Code diff and asks the user before applying it. Markdown containing fenced Mermaid diagrams is automatically rendered beside the diff. Use for generated documentation with diagrams and whenever the user requests visual confirmation.",
        ToolSchemaBuilder.Schema(
            "Review proposed full file content in VS Code before writing it.",
            """
            {"path":{"type":"string","description":"Target file, relative to the current working directory or an absolute path within it."},
             "content":{"type":"string","description":"The complete proposed content for the file."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var path = ToolSchemaBuilder.GetOptional(arguments, "path");
        if (string.IsNullOrWhiteSpace(path))
            return ToolResult.Fail("The 'path' argument is required.");

        if (!arguments.TryGetProperty("content", out var contentElement) || contentElement.ValueKind != JsonValueKind.String)
            return ToolResult.Fail("The 'content' argument is required and must be a string.");

        if (!context.UserInterface.IsInteractive)
            return ToolResult.Fail("VS Code review requires an interactive TUI so a person can approve or reject the change.");

        var workingDirectory = Path.GetFullPath(context.WorkingDirectory);
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path, workingDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ToolResult.Fail($"Invalid path: {ex.Message}");
        }

        if (!IsWithin(fullPath, workingDirectory))
            return ToolResult.Fail($"The review target must be inside the working directory: {workingDirectory}");

        var content = contentElement.GetString() ?? string.Empty;
        var displayPath = Path.GetRelativePath(workingDirectory, fullPath);
        var fileName = Path.GetFileName(fullPath);
        var reviewDirectory = Directory.CreateTempSubdirectory("noah-vscode-review-").FullName;
        var originalPath = Path.Combine(reviewDirectory, $"before-{fileName}");
        var proposedPath = Path.Combine(reviewDirectory, $"after-{fileName}");
        var decisionPath = Path.Combine(reviewDirectory, ".noah-decision");
        try
        {
            var original = File.Exists(fullPath)
                ? await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false)
                : string.Empty;

            await File.WriteAllTextAsync(originalPath, original, new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(proposedPath, content, new UTF8Encoding(false), ct).ConfigureAwait(false);

            await context.UserInterface.NotifyAsync(
                $"Reviewing {displayPath} in VS Code. Use Accept/Reject in the editor, or close the diff tab to decide here.", ct).ConfigureAwait(false);

            var startInfo = BuildStartInfo(originalPath, proposedPath, workingDirectory);
            EditorLaunchResult editorResult;
            try
            {
                editorResult = await _launchEditor(startInfo, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return await ConfirmWithoutEditorAsync(
                    context, displayPath, fullPath, content, ex.Message, ct).ConfigureAwait(false);
            }
            if (editorResult.ExitCode != 0)
            {
                var detail = $"VS Code exited with code {editorResult.ExitCode}.";
                if (!string.IsNullOrWhiteSpace(editorResult.StandardError))
                    detail += $" {editorResult.StandardError.Trim()}";
                return await ConfirmWithoutEditorAsync(
                    context, displayPath, fullPath, content, detail, ct).ConfigureAwait(false);
            }

            var reviewedContent = await File.ReadAllTextAsync(proposedPath, ct).ConfigureAwait(false);
            var legacyDecisionPath = Path.Combine(reviewDirectory, ".irl-decision");
            var effectiveDecisionPath = File.Exists(decisionPath)
                ? decisionPath
                : File.Exists(legacyDecisionPath)
                    ? legacyDecisionPath
                    : null;
            var editorDecision = effectiveDecisionPath is not null
                ? (await File.ReadAllTextAsync(effectiveDecisionPath, ct).ConfigureAwait(false)).Trim()
                : null;
            var apply = editorDecision switch
            {
                "accept" => true,
                "reject" => false,
                _ => await context.UserInterface.ConfirmAsync(
                    $"Apply the reviewed changes to {displayPath}?", ct).ConfigureAwait(false),
            };

            if (!apply)
                return ToolResult.Ok(new { path = fullPath, applied = false });

            await WriteAtomicallyAsync(fullPath, reviewedContent, ct).ConfigureAwait(false);

            return ToolResult.Ok(new
            {
                path = fullPath,
                applied = true,
                bytes = new FileInfo(fullPath).Length,
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"VS Code review failed: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(reviewDirectory, recursive: true); } catch { }
        }
    }

    private static async Task<ToolResult> ConfirmWithoutEditorAsync(
        ToolContext context,
        string displayPath,
        string fullPath,
        string proposedContent,
        string detail,
        CancellationToken ct)
    {
        await context.UserInterface.NotifyAsync(
            $"VS Code review is unavailable for {displayPath}: {detail}", ct).ConfigureAwait(false);
        var apply = await context.UserInterface.ConfirmAsync(
            $"Apply the proposed changes to {displayPath} without an editor diff?", ct).ConfigureAwait(false);
        if (!apply)
            return ToolResult.Ok(new { path = fullPath, applied = false, editorReviewAvailable = false });

        await WriteAtomicallyAsync(fullPath, proposedContent, ct).ConfigureAwait(false);
        return ToolResult.Ok(new
        {
            path = fullPath,
            applied = true,
            editorReviewAvailable = false,
            bytes = new FileInfo(fullPath).Length,
        });
    }

    private static async Task WriteAtomicallyAsync(string fullPath, string content, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var pending = Path.Combine(parent ?? Path.GetTempPath(), $".noah-review-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(pending, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(pending, fullPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); } catch { }
        }
    }

    private static ProcessStartInfo BuildStartInfo(string originalPath, string proposedPath, string workingDirectory)
    {
        var executable = Environment.GetEnvironmentVariable("NOAH_VSCODE")
            ?? Environment.GetEnvironmentVariable("IRL_VSCODE");
        if (string.IsNullOrWhiteSpace(executable)) executable = "code";

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--reuse-window");
        startInfo.ArgumentList.Add("--diff");
        startInfo.ArgumentList.Add(originalPath);
        startInfo.ArgumentList.Add(proposedPath);
        startInfo.ArgumentList.Add("--wait");
        return startInfo;
    }

    private static bool IsWithin(string path, string workingDirectory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = workingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(target, root, comparison)
            || target.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private static async Task<EditorLaunchResult> LaunchEditorAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) return new EditorLaunchResult(-1, "The VS Code process could not be started.");

        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await outputTask.ConfigureAwait(false);
            return new EditorLaunchResult(process.ExitCode, await errorTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}

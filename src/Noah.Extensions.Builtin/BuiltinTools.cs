using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin;

internal static class ToolSchemaBuilder
{
    public static JsonDocument Schema(string description, string propertiesJson)
    {
        var propertiesText = string.IsNullOrWhiteSpace(propertiesJson) ? "{}" : propertiesJson;
        return JsonDocument.Parse($"{{\"type\":\"object\",\"description\":{JsonSerializer.Serialize(description)},\"properties\":{propertiesText},\"additionalProperties\":false}}");
    }

    public static string? GetOptional(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var el) && el.ValueKind != JsonValueKind.Null ? el.GetString() : null;

    public static int GetInt(JsonElement arguments, string property, int defaultValue)
        => arguments.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : defaultValue;
}

/// <summary>Runs a shell command in a process and returns stdout/stderr/exit code.</summary>
public sealed class ShellExecTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "shell_exec",
        "Executes a command in the host shell and returns its output and exit code. To read or search files, use fs_read and fs_search instead.",
        ToolSchemaBuilder.Schema(
            "Run a command line in a shell.",
            """
            {"command":{"type":"string","description":"The command line to execute."},
             "cwd":{"type":"string","description":"Working directory. Defaults to the current working directory."},
             "timeoutMs":{"type":"integer","description":"Timeout in milliseconds. Defaults to 120000."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var command = ToolSchemaBuilder.GetOptional(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
            return ToolResult.Fail("The 'command' argument is required.");

        var rawCwd = ToolSchemaBuilder.GetOptional(arguments, "cwd");
        var timeoutMs = ToolSchemaBuilder.GetInt(arguments, "timeoutMs", 120_000);

        // Models sometimes hallucinate a working directory. Resolve it against
        // the current working directory; if it does not exist, fall back instead of
        // hard-failing on "directory name is invalid".
        string cwd;
        var cwdFallback = false;
        if (string.IsNullOrWhiteSpace(rawCwd))
        {
            cwd = context.WorkingDirectory;
        }
        else
        {
            var resolved = Path.GetFullPath(rawCwd, context.WorkingDirectory);
            if (Directory.Exists(resolved))
            {
                cwd = Path.GetFullPath(resolved);
            }
            else
            {
                cwd = context.WorkingDirectory;
                cwdFallback = true;
            }
        }

        if (!Directory.Exists(cwd))
        {
            cwd = context.WorkingDirectory;
            cwdFallback = true;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            startInfo.Arguments = $"/c {command}";
        }
        else
        {
            // Passed as one argument, so the shell sees quotes and backslashes unchanged.
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(ShellCommand.ForSh(command));
        }

        var output = new StringBuilder();
        var error = new StringBuilder();

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (error) error.AppendLine(e.Data); };

        try
        {
            if (!process.Start()) return ToolResult.Fail("Failed to start shell process.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) return ToolResult.Fail("Cancelled.");
            return ToolResult.Fail(DescribeTimeout(timeoutMs, 
                CommandOutput.Shorten(Snapshot(output), command, context.WorkingDirectory),
                CommandOutput.Shorten(Snapshot(error), command, context.WorkingDirectory)));
        }

        var fallback = cwdFallback ? "The requested cwd did not exist; the command ran in the current working directory instead." : null;
        var stdout = output.ToString().TrimEnd();
        var stderr = error.ToString().TrimEnd();
        var text = new StringBuilder($"exit code {process.ExitCode}");
        if (fallback is not null) text.Append('\n').Append(fallback);
        if (stdout.Length > 0) text.Append('\n').Append(CommandOutput.Shorten(stdout, command, context.WorkingDirectory));
        if (stderr.Length > 0) text.Append("\nstderr:\n").Append(CommandOutput.Shorten(stderr, command, context.WorkingDirectory));
        if (CSharpHints.For($"{stdout}\n{stderr}") is { Length: > 0 } hints) text.Append("\n\n").Append(hints);
        return ToolResult.Ok(
            new { exitCode = process.ExitCode, cwd, cwdFallback = fallback, stdout, stderr }, text.ToString());
    }

    // Output may still be arriving from a process that is being stopped.
    private static string Snapshot(StringBuilder text)
    {
        lock (text) return text.ToString().TrimEnd();
    }

    private static string DescribeTimeout(int timeoutMs, string output, string error)
    {
        var message = new StringBuilder($"Timed out after {timeoutMs}ms, so the command was stopped.");
        if (output.Length == 0 && error.Length == 0) return message.Append(" It printed nothing.").ToString();
        if (output.Length > 0) message.Append("\n\nstdout so far:\n").Append(output);
        if (error.Length > 0) message.Append("\n\nstderr so far:\n").Append(error);
        return message.ToString();
    }
}

/// <summary>Reads a UTF-8 text file (truncated) relative to the current working directory.</summary>
public sealed class FsReadTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "fs_read",
        "Reads a text file, or only the lines you need from it.",
        ToolSchemaBuilder.Schema(
            "Read a file as UTF-8 text.",
            """
            {"path":{"type":"string","description":"Path to the file (absolute or relative to the current working directory)."},
             "startLine":{"type":"integer","description":"First line to read. Defaults to 1."},
             "endLine":{"type":"integer","description":"Last line to read. Defaults to the end."}}
            """));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var path = ToolSchemaBuilder.GetOptional(arguments, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(ToolResult.Fail("The 'path' argument is required."));

        var fullPath = Path.GetFullPath(path, context.WorkingDirectory);
        if (!File.Exists(fullPath))
            return Task.FromResult(ToolResult.Fail($"File not found: {fullPath}"));

        var maxBytes = ToolSchemaBuilder.GetInt(arguments, "maxBytes", 256_000);
        var info = new FileInfo(fullPath);
        var buffer = new byte[Math.Min(maxBytes, info.Length)];
        using var stream = File.OpenRead(fullPath);
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var content = Encoding.UTF8.GetString(buffer, 0, count);
        var truncated = count < info.Length;
        var total = Math.Max(1, content.Count(c => c == '\n') + (content.EndsWith('\n') ? 0 : 1));
        var start = Math.Max(1, ToolSchemaBuilder.GetInt(arguments, "startLine", 1));
        var end = Math.Min(total, ToolSchemaBuilder.GetInt(arguments, "endLine", total));
        if (start > total)
            return Task.FromResult(ToolResult.Fail($"startLine {start} is past the end: {path} has {total} lines."));
        if (end < start)
            return Task.FromResult(ToolResult.Fail("endLine must not be before startLine."));
        var whole = start == 1 && end == total;
        if (!whole) content = string.Join('\n', content.Split('\n')[(start - 1)..end]);

        var heading = ProjectFiles.Display(fullPath, context.WorkingDirectory)
            + (whole ? $" ({total} lines)" : $" (lines {start}-{end} of {total})")
            + (truncated ? $" [only the first {count} of {info.Length} bytes were read]" : string.Empty);
        return Task.FromResult(ToolResult.Ok(
            new { path = fullPath, size = info.Length, read = count, lines = total, startLine = start, endLine = end, truncated, content },
            heading + "\n" + content.TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd('\r')));
    }
}

/// <summary>Writes UTF-8 text to a file, creating parent directories as needed.</summary>
public sealed class FsWriteTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "fs_write",
        "Writes a whole UTF-8 text file (creating directories if missing). To change part of an existing file, use fs_edit.",
        ToolSchemaBuilder.Schema(
            "Write text content to a file.",
            """
            {"path":{"type":"string","description":"Path to the file."},
             "content":{"type":"string","description":"The full text content to write."},
             "overwrite":{"type":"boolean","description":"Overwrite an existing file. Defaults to true."}}
            """));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var path = ToolSchemaBuilder.GetOptional(arguments, "path");
        var content = ToolSchemaBuilder.GetOptional(arguments, "content");
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(ToolResult.Fail("The 'path' argument is required."));

        var overwrite = arguments.TryGetProperty("overwrite", out var ow) ? ow.GetBoolean() : true;
        var fullPath = Path.GetFullPath(path, context.WorkingDirectory);
        if (File.Exists(fullPath) && !overwrite)
            return Task.FromResult(ToolResult.Fail($"File already exists: {fullPath}"));

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, content ?? string.Empty);
        return Task.FromResult(ToolResult.Ok(new { path = fullPath, bytes = new FileInfo(fullPath).Length }));
    }
}

/// <summary>Lists a directory's immediate entries.</summary>
public sealed class FsListTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "fs_list",
        "Lists the entries of a directory. Folders end in / and files show their size in bytes.",
        ToolSchemaBuilder.Schema(
            "List a directory.",
            """
            {"path":{"type":"string","description":"Directory to list. Defaults to the current working directory."}}
            """));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var path = ToolSchemaBuilder.GetOptional(arguments, "path") ?? context.WorkingDirectory;
        var fullPath = Path.GetFullPath(path, context.WorkingDirectory);
        if (!Directory.Exists(fullPath))
            return Task.FromResult(ToolResult.Fail($"Directory not found: {fullPath}"));

        var entries = Directory.EnumerateFileSystemEntries(fullPath)
            .OrderBy(e => e, StringComparer.Ordinal)
            .Select(e =>
            {
                var isDir = Directory.Exists(e);
                return new
                {
                    name = Path.GetFileName(e),
                    kind = isDir ? "dir" : "file",
                    size = isDir ? (long?)null : new FileInfo(e).Length,
                    modified = DateTimeOffset.FromFileTime(File.GetLastWriteTimeUtc(e).ToFileTimeUtc()),
                };
            })
            .ToList();

        var text = entries.Count == 0
            ? "The folder is empty."
            : string.Join('\n', entries.Select(e => e.size is { } size ? $"{e.name} {size}" : e.name + "/"));
        return Task.FromResult(ToolResult.Ok(new { path = fullPath, entries }, text));
    }
}

/// <summary>Globs files under a directory using simple patterns.</summary>
public sealed class FsGlobTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "fs_glob",
        "Finds files under a directory matching a pattern (e.g. **/*.cs, src/*.md, tests/**/*.{cs,json}). Skips build output unless the pattern names its folder.",
        ToolSchemaBuilder.Schema(
            "Glob files.",
            """
            {"pattern":{"type":"string","description":"Glob pattern relative to base. * and ? match within a folder, ** matches any depth, {a,b} matches either."},
             "base":{"type":"string","description":"Base directory. Defaults to the current working directory."}}
            """));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var pattern = ToolSchemaBuilder.GetOptional(arguments, "pattern");
        if (string.IsNullOrWhiteSpace(pattern))
            return Task.FromResult(ToolResult.Fail("The 'pattern' argument is required."));

        var baseDir = ToolSchemaBuilder.GetOptional(arguments, "base") ?? context.WorkingDirectory;
        var fullBase = Path.GetFullPath(baseDir, context.WorkingDirectory);
        if (!Directory.Exists(fullBase))
            return Task.FromResult(ToolResult.Fail($"Directory not found: {fullBase}"));

        var relative = OperatingSystem.IsWindows() ? pattern.Replace('\\', '/') : pattern;
        if (Path.IsPathRooted(relative))
        {
            var root = fullBase.Replace('\\', '/').TrimEnd('/') + "/";
            if (!relative.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(ToolResult.Fail($"The pattern is outside {fullBase}. Pass the folder as 'base' and a pattern relative to it."));
            relative = relative[root.Length..];
        }
        if (relative.Split('/').Contains(".."))
            return Task.FromResult(ToolResult.Fail("The pattern cannot contain '..'. Pass the folder as 'base' and a pattern relative to it."));

        List<string> results;
        try
        {
            var glob = new GlobPattern(relative);
            if (!Directory.Exists(Path.Combine(fullBase, glob.Folder)))
                return Task.FromResult(ToolResult.Fail($"Directory not found: {Path.Combine(fullBase, glob.Folder)}"));

            results = new List<string>();
            foreach (var file in glob.Enumerate(fullBase))
            {
                ct.ThrowIfCancellationRequested();
                results.Add(file);
                if (results.Count >= 500) break;
            }
            results.Sort(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(ToolResult.Fail(ex.Message));
        }

        var truncated = results.Count >= 500;
        var text = results.Count == 0
            ? "No files match."
            : string.Join('\n', results.Select(file => ProjectFiles.Display(file, context.WorkingDirectory)))
                + (truncated ? "\n[Stopped at 500 files. Use a narrower pattern.]" : string.Empty);
        return Task.FromResult(ToolResult.Ok(
            new { baseDirectory = fullBase, pattern, count = results.Count, truncated, files = results }, text));
    }
}
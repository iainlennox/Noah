using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Hooks;
using Noah.Sdk.Tools;

namespace Noah.Core.Guards;

/// <summary>
/// Off-by-default safety rail. When <see cref="Enabled"/>, it intercepts every
/// tool call via the <c>tool_call</c> lifecycle hook and blocks calls that
/// escape the session working directory or run destructive shell verbs.
/// Blocked calls are re-routed to the <c>guard_blocked</c> tool so the model
/// sees a recoverable error instead of crashing the loop.
/// Opt in per session with <c>/yolo</c> — off means unrestricted ("yolo") mode.
/// </summary>
public sealed class GuardRail
{
    private static readonly string[] DestructiveVerbs =
    {
        "del", "erase", "rd", "rmdir", "rm", "deltree", "format", "wipe", "remove-item", "ri", "cipher",
    };

    public string WorkingDirectory { get; }

    public bool Enabled { get; set; }

    /// <summary>
    /// Optional file-access boundary applied even when the general safety rail is disabled.
    /// Domain postures can use this to prevent structured tools from reading neighboring workspaces.
    /// </summary>
    public string? ConfinementRoot { get; private set; }

    public GuardRail(string workingDirectory)
    {
        WorkingDirectory = Path.GetFullPath(workingDirectory);
    }

    public void ConfineFileAccessTo(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ConfinementRoot = Path.GetFullPath(root, WorkingDirectory);
    }

    public void ClearFileAccessConfinement() => ConfinementRoot = null;

    public async Task<ToolCallArgs> EvaluateAsync(ToolCallArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var confinementReason = ConfinementRoot is null ? null : args.ToolName switch
        {
            "shell_exec" => EvalShellConfinement(args.Arguments),
            "fs_read" or "fs_write" or "fs_edit" or "fs_list" or "fs_search" or "vscode_review" => EvalPath(args.Arguments, "path", ConfinementRoot, repositoryConfinement: true),
            "fs_glob" => EvalPath(args.Arguments, "base", ConfinementRoot, repositoryConfinement: true),
            _ => null,
        };
        if (confinementReason is not null)
            return new ToolCallArgs("guard_blocked", BuildBlockedPayload(args.ToolName, args.Arguments, confinementReason), args.Services);

        if (!Enabled) return args;

        var reason = args.ToolName switch
        {
            "shell_exec" => EvalShell(args.Arguments),
            "fs_read" or "fs_write" or "fs_edit" or "fs_list" or "fs_search" or "vscode_review" => EvalPath(args.Arguments, "path", WorkingDirectory, repositoryConfinement: false),
            "fs_glob" => EvalPath(args.Arguments, "base", WorkingDirectory, repositoryConfinement: false),
            _ => null,
        };

        return reason is null
            ? args
            : new ToolCallArgs("guard_blocked", BuildBlockedPayload(args.ToolName, args.Arguments, reason), args.Services);
    }

    private string? EvalShell(JsonElement arguments)
    {
        var command = GetString(arguments, "command");
        if (!string.IsNullOrWhiteSpace(command))
        {
            var token = command.TrimStart().TrimStart('"').Split(' ', 2)[0].ToLowerInvariant();
            if (DestructiveVerbs.Contains(token) || command.Contains("rm -r"))
                return $"command '{Short(command)}' uses the destructive verb '{token}'. " +
                       "Deleting files is blocked by the guards.";
        }

        var cwd = GetString(arguments, "cwd");
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            var resolved = Path.GetFullPath(cwd, WorkingDirectory);
            if (!IsWithin(resolved, WorkingDirectory))
                return $"cwd '{cwd}' is outside the session directory '{WorkingDirectory}'.";
        }

        return null;
    }

    private string? EvalShellConfinement(JsonElement arguments)
    {
        var command = GetString(arguments, "command");
        if (!string.IsNullOrWhiteSpace(command)
            && (command.Contains("../", StringComparison.Ordinal)
                || command.Contains("..\\", StringComparison.Ordinal)))
            return $"command '{Short(command)}' contains parent-directory traversal. " +
                   $"Business Central file access is confined to '{ConfinementRoot}'.";
        if (!string.IsNullOrWhiteSpace(command)
            && FindOutsideAbsoluteArgument(command, ConfinementRoot!) is { } outside)
            return $"command '{Short(command)}' references '{outside}', which is outside the " +
                   $"Business Central repository boundary '{ConfinementRoot}'.";

        var cwd = GetString(arguments, "cwd") ?? WorkingDirectory;
        var resolved = Path.GetFullPath(cwd, WorkingDirectory);
        return IsWithin(resolved, ConfinementRoot!)
            ? null
            : $"cwd '{cwd}' is outside the Business Central repository boundary '{ConfinementRoot}'.";
    }

    private static string? FindOutsideAbsoluteArgument(string command, string boundary)
    {
        var tokens = command.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < tokens.Length; i++)
        {
            var candidate = tokens[i].Trim('\'', '"', '(', ')', '[', ']', '{', '}', ',', ';');
            var assignment = candidate.IndexOf('=');
            if (assignment > 0 && assignment < candidate.Length - 1)
                candidate = candidate[(assignment + 1)..].Trim('\'', '"');
            if (!Path.IsPathRooted(candidate)) continue;

            string resolved;
            try
            {
                resolved = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!IsWithin(resolved, boundary)) return candidate;
        }

        return null;
    }

    private string? EvalPath(JsonElement arguments, string property, string boundary, bool repositoryConfinement)
    {
        var value = GetString(arguments, property);
        if (string.IsNullOrWhiteSpace(value)) return null;
        var resolved = Path.GetFullPath(value, WorkingDirectory);
        if (!IsWithin(resolved, boundary))
            return repositoryConfinement
                ? $"{property} '{value}' resolves outside the allowed directory '{boundary}'. " +
                  "File access is confined to the current workspace boundary."
                : $"{property} '{value}' resolves outside the session directory '{WorkingDirectory}'. " +
                  "The guards confine file access to the working directory.";
        return null;
    }

    private static bool IsWithin(string path, string boundary)
    {
        var target = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = boundary.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(target, root, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetString(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string Short(string value, int max = 60)
        => value.Length <= max ? value : value[..max] + "\u2026";

    private static JsonElement BuildBlockedPayload(string tool, JsonElement original, string reason)
    {
        var node = new JsonObject
        {
            ["tool"] = tool,
            ["reason"] = reason,
            ["originalArguments"] = JsonNode.Parse(original.GetRawText()) ?? new JsonObject(),
        };
        return JsonDocument.Parse(node.ToJsonString(Noah.Sdk.Json.NoahJson.Options)).RootElement.Clone();
    }
}

/// <summary>Reports a blocked call back to the model as a recoverable error.</summary>
public sealed class GuardBlockedTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "guard_blocked",
        "Internal: a tool call was blocked by the guards. Read the reason and adapt.",
        JsonDocument.Parse("""{"type":"object","properties":{"tool":{"type":"string"},"reason":{"type":"string"}},"required":["reason"]}"""));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var reason = arguments.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
            ? reasonEl.GetString()
            : "blocked by guards";
        return Task.FromResult(ToolResult.Fail($"Blocked by guards: {reason}"));
    }
}

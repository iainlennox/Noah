using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;

namespace Noah.Extensions.BusinessCentral;

/// <summary>
/// Protects the developer's uncommitted work. When a workflow is refused because
/// the Git tree is not clean, a model may try to satisfy the check by deleting,
/// stashing or committing those files. This blocks such shell commands until the
/// tree is clean again. It recognizes common commands and is not a sandbox.
/// </summary>
internal sealed partial class UncommittedWorkGuard(IAlGitRunner git, string workingDirectory)
{
    /// <summary>Stable phrase that identifies the refusal in a tool result.</summary>
    internal const string RefusalPhrase = "uncommitted or untracked changes";

    internal const string RefusalMessage =
        "The Git working tree has " + RefusalPhrase + ". They belong to the developer: do not commit, stash, " +
        "move or delete them. Stop, tell the developer which files 'git status' lists, and ask them to deal with those files before retrying.";

    private volatile bool _active;

    public void Reset() => _active = false;

    public Task<ToolResultArgs> ObserveAsync(ToolResultArgs args, CancellationToken ct)
    {
        if (args.IsError && args.ToolName == "al_workflow"
            && args.ResultText.Contains(RefusalPhrase, StringComparison.Ordinal))
            _active = true;
        return Task.FromResult(args);
    }

    public async Task<ToolCallArgs> EvaluateAsync(ToolCallArgs args, CancellationToken ct)
    {
        if (!_active || args.ToolName != "shell_exec"
            || !args.Arguments.TryGetProperty("command", out var element)
            || element.ValueKind != JsonValueKind.String
            || !ClearsWork(element.GetString()!))
            return args;

        var status = await git.RunAsync(
            workingDirectory, ["status", "--porcelain", "--untracked-files=normal"], ct).ConfigureAwait(false);
        if (status.Ok && string.IsNullOrWhiteSpace(status.Output))
        {
            _active = false;
            return args;
        }

        var payload = new JsonObject
        {
            ["tool"] = args.ToolName,
            ["reason"] = RefusalMessage,
            ["originalArguments"] = JsonNode.Parse(args.Arguments.GetRawText()),
        };
        return args with
        {
            ToolName = "guard_blocked",
            Arguments = JsonDocument.Parse(payload.ToJsonString(NoahJson.Options)).RootElement.Clone(),
        };
    }

    internal static bool ClearsWork(string command)
        => FileCommandRegex().IsMatch(command) || GitCommandRegex().IsMatch(command);

    // A command name counts only where a shell would run it, so "cat rm.txt" is allowed.
    [GeneratedRegex(
        @"(?:^|[;&|(`{""'\n]|\b(?:sudo|xargs|exec|env|then|do|else|command)\s)\s*(?:/\S*/)?(?:rm|rmdir|unlink|shred|trash|mv|move|del|erase|rd|remove-item|move-item|truncate)(?=\s|$)|\bfind\b[^;&|\n]*\s-(?:delete|exec(?:dir)?\s+(?:rm|mv))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileCommandRegex();

    [GeneratedRegex(
        @"\bgit(?:\s+-[cC]\s+\S+|\s+--?[\w-]+(?:=\S+)?)*\s+(?:stash(?!\s+(?:list|show)\b)|clean|reset|checkout|switch|restore|rm|mv|add|commit)(?=\s|$|[;&|)""'])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitCommandRegex();
}

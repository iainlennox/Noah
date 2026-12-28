using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;

namespace Noah.Extensions.BusinessCentral;

/// <summary>
/// Routes direct file writes through interactive review while Business Central posture is active.
/// Domain tools continue to own their constrained workflow-state and generated-report writes.
/// </summary>
public sealed partial class BusinessCentralReviewPolicy
{
    private readonly string? _workingDirectory;
    private readonly WorkBranchValidator _validateWorkBranch;

    internal delegate Task<AlWorkBranchValidation> WorkBranchValidator(
        string workingDirectory, string expectedBranch, CancellationToken ct);

    public BusinessCentralReviewPolicy(string? workingDirectory = null)
        : this(workingDirectory, new GitAlRepositorySynchronizer().ValidateWorkBranchAsync)
    {
    }

    internal BusinessCentralReviewPolicy(string? workingDirectory, WorkBranchValidator validateWorkBranch)
    {
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : Path.GetFullPath(workingDirectory);
        _validateWorkBranch = validateWorkBranch;
    }

    public bool Enabled { get; set; } = true;

    public async Task<ToolCallArgs> EvaluateAsync(ToolCallArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled) return args;

        if (args.ToolName.Equals("fs_edit", StringComparison.Ordinal))
            return Block(args,
                "Business Central posture does not allow direct file edits. " +
                "Prepare complete proposed file content and use vscode_review so the developer can approve the diff.");

        if (args.ToolName is "fs_write" or "vscode_review")
        {
            var branchError = await ValidateActiveWorkflowBranchAsync(ct).ConfigureAwait(false);
            if (branchError is not null) return Block(args, branchError);
        }

        var pathError = ValidateAlObjectPath(args);
        if (pathError is not null) return Block(args, pathError);

        if (args.ToolName.Equals("fs_write", StringComparison.Ordinal))
            return RouteToReview(args);

        if (args.ToolName.Equals("shell_exec", StringComparison.Ordinal)
            && args.Arguments.TryGetProperty("command", out var commandElement)
            && commandElement.ValueKind == JsonValueKind.String
            && IsLikelyFileMutation(commandElement.GetString() ?? string.Empty))
            return Block(args,
                "Business Central posture does not allow shell-based file edits. " +
                "Prepare complete proposed file content and use vscode_review so the developer can approve the diff.");

        return args;
    }

    private async Task<string?> ValidateActiveWorkflowBranchAsync(CancellationToken ct)
    {
        if (_workingDirectory is null) return null;
        var state = await AlWorkflowTool.ReadStateAsync(
            AlWorkflowTool.ResolveStatePath(_workingDirectory), ct).ConfigureAwait(false);
        if (state is null || state.Phase is "complete" or "abandoned" || string.IsNullOrWhiteSpace(state.Branch))
            return null;
        var validation = await _validateWorkBranch(_workingDirectory, state.Branch, ct).ConfigureAwait(false);
        return validation.Succeeded ? null : validation.Message ?? "Check out the active Business Central workflow branch before proposing file changes.";
    }

    private string? ValidateAlObjectPath(ToolCallArgs args)
    {
        if (_workingDirectory is null || !UsesScaffoldObjectFolders(_workingDirectory)) return null;
        if (args.ToolName is not ("fs_write" or "vscode_review")) return null;
        if (!args.Arguments.TryGetProperty("path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || pathElement.GetString() is not { } path
            || !path.EndsWith(".al", StringComparison.OrdinalIgnoreCase)) return null;
        if (!args.Arguments.TryGetProperty("content", out var contentElement)
            || contentElement.ValueKind != JsonValueKind.String) return null;

        var folder = ObjectFolder(contentElement.GetString() ?? string.Empty);
        if (folder is null) return null;
        try
        {
            var fullPath = Path.GetFullPath(path, _workingDirectory);
            var expectedRoot = Path.GetFullPath(Path.Combine(_workingDirectory, "src", folder))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (fullPath.StartsWith(expectedRoot, comparison)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return $"The scaffolded project stores this AL object type under src/{folder}/. " +
               $"Propose the file there instead of '{path}'.";
    }

    private static bool UsesScaffoldObjectFolders(string workingDirectory)
        => Directory.Exists(Path.Combine(workingDirectory, "src", "tables"))
           && Directory.Exists(Path.Combine(workingDirectory, "src", "pages"))
           && Directory.Exists(Path.Combine(workingDirectory, "src", "codeunits"));

    private static string? ObjectFolder(string content)
    {
        var match = AlObjectDeclarationRegex().Match(content);
        if (!match.Success) return null;
        return match.Groups["type"].Value.ToLowerInvariant() switch
        {
            "table" => "tables",
            "tableextension" => "tableextensions",
            "page" => "pages",
            "pageextension" => "pageextensions",
            "pagecustomization" => "pagecustomizations",
            "codeunit" => "codeunits",
            "report" => "reports",
            "reportextension" => "reportextensions",
            "query" => "queries",
            "xmlport" => "xmlports",
            "enum" => "enums",
            "enumextension" => "enumextensions",
            "interface" => "interfaces",
            "permissionset" => "permissionsets",
            "permissionsetextension" => "permissionsetextensions",
            "profile" => "profiles",
            "controladdin" => "controladdins",
            "entitlement" => "entitlements",
            _ => null,
        };
    }

    private static ToolCallArgs RouteToReview(ToolCallArgs args)
    {
        var payload = new JsonObject();
        if (args.Arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
            payload["path"] = path.GetString();
        if (args.Arguments.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            payload["content"] = content.GetString();

        return new ToolCallArgs(
            "vscode_review",
            JsonDocument.Parse(payload.ToJsonString(NoahJson.Options)).RootElement.Clone(),
            args.Services);
    }

    private static ToolCallArgs Block(ToolCallArgs args, string reason)
    {
        var payload = new JsonObject
        {
            ["tool"] = args.ToolName,
            ["reason"] = reason,
            ["originalArguments"] = JsonNode.Parse(args.Arguments.GetRawText()) ?? new JsonObject(),
        };
        return new ToolCallArgs(
            "guard_blocked",
            JsonDocument.Parse(payload.ToJsonString(NoahJson.Options)).RootElement.Clone(),
            args.Services);
    }

    private static bool IsLikelyFileMutation(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (WriteRedirectionRegex().IsMatch(command)) return true;
        return MutatingCommandRegex().IsMatch(command);
    }

    [GeneratedRegex(@"(?<!\d)>{1,2}(?!\s*/dev/null\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WriteRedirectionRegex();

    [GeneratedRegex(
        @"(?:^|[;&|]\s*)(?:sudo\s+)?(?:cp|mv|touch|mkdir|install|truncate|rm|rmdir)\b|\b(?:sed|perl)\s+[^;&|]*(?:-i|-pi)\b|\btee\b|\bgit\s+(?:apply|checkout|restore|clean|reset|mv|rm)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutatingCommandRegex();

    [GeneratedRegex(
        @"^\s*(?<type>tableextension|pageextension|reportextension|enumextension|permissionsetextension|pagecustomization|controladdin|permissionset|codeunit|table|page|report|query|xmlport|enum|interface|profile|entitlement)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex AlObjectDeclarationRegex();
}

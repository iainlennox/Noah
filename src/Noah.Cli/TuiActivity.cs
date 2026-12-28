using System.Text.Json;
using Noah.Sdk.Models;

namespace Noah.Cli;

/// <summary>Turns implementation-level tool calls into concise user-facing activity descriptions.</summary>
internal sealed record TuiActivity(string Label, string? Detail = null)
{
    public string Display => string.IsNullOrWhiteSpace(Detail) ? Label : $"{Label} · {Detail}";

    public static TuiActivity ForTool(ToolCallInfo call) => ForTool(call.Name, call.Arguments);

    public static TuiActivity ForTool(string name, JsonElement arguments)
    {
        var normalized = name.ToLowerInvariant();
        return normalized switch
        {
            "al_project" => new("Inspecting the Business Central project"),
            "al_objects" => new("Inventorying AL objects"),
            "al_downloadsymbols" => new("Downloading Business Central symbols"),
            "al_symbolsearch" => SymbolSearch(arguments),
            "microsoft_docs_search" => new("Researching Microsoft Learn", First(arguments, "query")),
            "microsoft_docs_fetch" => new("Reading Microsoft documentation", HostOrValue(First(arguments, "url"))),
            "al_init" => new("Creating the Business Central extension", First(arguments, "name")),
            "al_build" => new("Compiling the Business Central extension"),
            "al_test" => new("Running Business Central AL tests", First(arguments, "description")),
            "al_validate" => new("Validating Business Central behavior", First(arguments, "description")),
            "al_bug" => new("Documenting a confirmed bug", First(arguments, "title")),
            "al_audit" => new("Verifying implementation evidence"),
            "al_questions" => new("Preparing a question for review"),
            "al_workflow" => Workflow(arguments),
            "consult_model" => Consult(arguments),
            "task_complete" => new("Checking the finished task"),
            "skill_load" => new("Loading specialist guidance", First(arguments, "name")),
            "fs_read" => new("Reading source", FileDetail(arguments, "path")),
            "fs_list" => new("Inspecting project files", FileDetail(arguments, "path")),
            "fs_glob" => new("Searching project files", First(arguments, "pattern")),
            "fs_write" => new(IsAlFile(arguments) ? "Writing AL code" : "Writing a project file", FileDetail(arguments, "path")),
            "fs_edit" => new(IsAlFile(arguments) ? "Editing AL code" : "Editing a project file", FileDetail(arguments, "path")),
            "vscode_review" => new(IsAlFile(arguments) ? "Reviewing proposed AL code" : "Reviewing a proposed change", FileDetail(arguments, "path")),
            "fs_search" => new("Searching the project", First(arguments, "pattern")),
            "shell_exec" => Shell(arguments),
            "switch_model" => new("Switching model", First(arguments, "name")),
            _ => new("Running a tool", name),
        };
    }

    private static TuiActivity Workflow(JsonElement arguments)
        => First(arguments, "action")?.ToLowerInvariant() switch
        {
            "initialize" => new("Synchronizing the repository and starting the workflow"),
            "initialize_small" => new("Synchronizing the repository and starting a small edit"),
            "draft" => new("Drafting the extension specification"),
            "confirm" => new("Recording specification approval"),
            "plan" => new("Creating the implementation plan"),
            "confirm_plan" => new("Recording implementation-plan approval"),
            "start" => new("Starting implementation", NumberDetail(arguments, "taskNumber")),
            "complete" => new("Completing implementation work", NumberDetail(arguments, "taskNumber")),
            "complete_small" => new("Completing the validated small edit"),
            "abandon" => new("Archiving the abandoned workflow"),
            "status" => new("Checking workflow status"),
            _ => new("Updating the Business Central workflow"),
        };

    private static TuiActivity Consult(JsonElement arguments)
        => First(arguments, "role")?.ToLowerInvariant() switch
        {
            "spec-review" => new("Reviewing the specification with a second model"),
            "code-review" => new("Reviewing the proposed code with a second model"),
            var role when !string.IsNullOrWhiteSpace(role) => new("Consulting a second model", role),
            _ => new("Consulting a second model"),
        };

    private static TuiActivity SymbolSearch(JsonElement arguments)
    {
        var parts = new List<string>();
        var target = First(arguments, "objectName", "query");
        if (!string.IsNullOrWhiteSpace(target)) parts.Add(target);
        parts.Add(First(arguments, "scope") ?? "dependencies");
        if (arguments.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
        {
            var kind = kinds.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(kind)) parts.Add(kind);
        }
        return new TuiActivity("Reading Business Central symbols", string.Join(" · ", parts));
    }

    internal static string? SymbolSearchResult(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (!document.RootElement.TryGetProperty("review", out var review)) return null;
            var count = review.TryGetProperty("resultCount", out var resultCount) && resultCount.TryGetInt32(out var parsed)
                ? parsed
                : 0;
            var scope = review.TryGetProperty("scope", out var scopeElement) ? scopeElement.GetString() : null;
            var truncated = review.TryGetProperty("truncated", out var truncatedElement)
                            && truncatedElement.ValueKind == JsonValueKind.True;
            return $"{count} symbol{(count == 1 ? string.Empty : "s")}" +
                   (string.IsNullOrWhiteSpace(scope) ? string.Empty : $" · {scope}") +
                   (truncated ? " · truncated" : string.Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TuiActivity Shell(JsonElement arguments)
    {
        var command = First(arguments, "command") ?? string.Empty;
        var lower = command.ToLowerInvariant();
        if (lower.Contains("dotnet test", StringComparison.Ordinal) || lower.Contains("npm test", StringComparison.Ordinal))
            return new("Running tests");
        if (lower.Contains("dotnet build", StringComparison.Ordinal) || lower.Contains(" alc", StringComparison.Ordinal))
            return new("Building the project");
        if (lower.StartsWith("git ", StringComparison.Ordinal) || lower.Contains(" git ", StringComparison.Ordinal))
            return new("Updating the Git repository");
        if (lower.StartsWith("rg ", StringComparison.Ordinal) || lower.StartsWith("find ", StringComparison.Ordinal))
            return new("Searching the project");
        return new("Running a project command", Short(command, 56));
    }

    private static bool IsAlFile(JsonElement arguments)
        => First(arguments, "path")?.EndsWith(".al", StringComparison.OrdinalIgnoreCase) == true;

    private static string? FileDetail(JsonElement arguments, string property)
    {
        var path = First(arguments, property);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        return Short(slash >= 0 ? normalized[(slash + 1)..] : normalized, 56);
    }

    private static string? NumberDetail(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var value) && value.TryGetInt32(out var number)
            ? $"task {number}"
            : null;

    private static string? First(JsonElement arguments, params string[] properties)
    {
        foreach (var property in properties)
            if (arguments.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()))
                return Short(value.GetString()!, 72);
        return null;
    }

    private static string? HostOrValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri.Host : value;
    }

    private static string Short(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";
}

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Records a confirmed defect found while reviewing an existing AL extension.</summary>
public sealed partial class AlBugTool : ITool
{
    internal const string BugsPath = "Docs/bugs";
    private readonly BusinessCentralAuthoringOptions _authoring;

    public AlBugTool()
        : this(new BusinessCentralAuthoringOptions())
    {
    }

    public AlBugTool(BusinessCentralAuthoringOptions authoring)
    {
        _authoring = authoring;
    }

    public ToolSchema Schema { get; } = new(
        "al_bug",
        "Records a confirmed bug found while reviewing an existing Business Central extension under Docs/bugs.",
        AlToolSupport.Schema("Create a numbered, consultant-readable Business Central bug finding.",
            """
            {"title":{"type":"string","description":"Short description used in the heading and filename."},
             "description":{"type":"string","description":"Plain-language explanation of what is wrong and why it matters."},
             "severity":{"type":"string","enum":["Low","Medium","High","Critical"],"description":"Assessed business severity. Defaults to Medium."},
             "affectedAreas":{"type":"array","maxItems":20,"items":{"type":"string"},"description":"Affected AL objects, files, pages, processes or user roles."},
             "evidence":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"string"},"description":"Concrete source observations, diagnostics or reproduced behavior supporting the finding."},
             "reproductionSteps":{"type":"array","maxItems":20,"items":{"type":"string"},"description":"Ordered steps that reproduce the problem."},
             "expectedBehavior":{"type":"string","description":"What should happen."},
             "actualBehavior":{"type":"string","description":"What happens instead."},
             "recommendation":{"type":"string","description":"Suggested correction or next investigation step."}}
            """, "title", "description", "evidence"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, null);
            if (!_authoring.IsComplete)
                return ToolResult.Fail(
                    "Business Central authoring identity is required before creating a bug document. " +
                    "Configure companyName, developerName and developerEmail, then retry.");

            var title = AlToolSupport.String(arguments, "title")?.Trim();
            var description = AlToolSupport.String(arguments, "description")?.Trim();
            var evidence = Strings(arguments, "evidence");
            if (string.IsNullOrWhiteSpace(title)) return ToolResult.Fail("The 'title' argument is required.");
            if (string.IsNullOrWhiteSpace(description)) return ToolResult.Fail("The 'description' argument is required.");
            if (evidence.Count == 0) return ToolResult.Fail("At least one concrete evidence item is required before recording a bug.");

            var severity = NormalizeSeverity(AlToolSupport.String(arguments, "severity"));
            if (severity is null) return ToolResult.Fail("Severity must be Low, Medium, High or Critical.");

            var directory = Path.Combine(project, BugsPath);
            Directory.CreateDirectory(directory);
            var number = NextNumber(directory);
            var bugId = $"Bug{number:000}";
            var file = Path.Combine(directory, $"{bugId}-{Slug(title)}.md");
            while (File.Exists(file))
            {
                number++;
                bugId = $"Bug{number:000}";
                file = Path.Combine(directory, $"{bugId}-{Slug(title)}.md");
            }

            var content = Render(
                bugId,
                title,
                description,
                severity,
                Strings(arguments, "affectedAreas"),
                evidence,
                Strings(arguments, "reproductionSteps"),
                AlToolSupport.String(arguments, "expectedBehavior"),
                AlToolSupport.String(arguments, "actualBehavior"),
                AlToolSupport.String(arguments, "recommendation"));
            await File.WriteAllTextAsync(file, content, new UTF8Encoding(false), ct).ConfigureAwait(false);

            return ToolResult.Ok(new
            {
                bugId,
                title,
                severity,
                status = "Open",
                path = file,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return ToolResult.Fail($"Could not record the Business Central bug finding: {ex.Message}");
        }
    }

    private string Render(
        string bugId,
        string title,
        string description,
        string severity,
        IReadOnlyList<string> affectedAreas,
        IReadOnlyList<string> evidence,
        IReadOnlyList<string> reproductionSteps,
        string? expectedBehavior,
        string? actualBehavior,
        string? recommendation)
    {
        var date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var text = new StringBuilder()
            .AppendLine("<!--")
            .AppendLine($"  Company:      {_authoring.CompanyName}")
            .AppendLine($"  Author:       {_authoring.DeveloperName} <{_authoring.DeveloperEmail}>")
            .AppendLine($"  Created:      {date}")
            .AppendLine($"  Last Updated: {date}")
            .AppendLine($"  Updated By:   {_authoring.DeveloperName} <{_authoring.DeveloperEmail}>")
            .AppendLine("-->")
            .AppendLine()
            .AppendLine($"# {bugId}: {title}")
            .AppendLine()
            .AppendLine("| Field | Value |")
            .AppendLine("|---|---|")
            .AppendLine("| Status | Open |")
            .AppendLine($"| Severity | {severity} |")
            .AppendLine($"| Found | {date} |")
            .AppendLine()
            .AppendLine("## What was found")
            .AppendLine()
            .AppendLine(description)
            .AppendLine();

        AppendList(text, "Affected areas", affectedAreas, "No specific object or process was recorded.");
        AppendOptional(text, "Expected behaviour", expectedBehavior);
        AppendOptional(text, "Actual behaviour", actualBehavior);
        AppendList(text, "Evidence", evidence, null);
        AppendNumberedList(text, "How to reproduce", reproductionSteps);
        AppendOptional(text, "Recommended next step", recommendation);
        return text.ToString();
    }

    private static void AppendList(StringBuilder text, string heading, IReadOnlyList<string> items, string? emptyText)
    {
        text.AppendLine($"## {heading}").AppendLine();
        if (items.Count == 0)
        {
            if (emptyText is not null) text.AppendLine(emptyText).AppendLine();
            return;
        }
        foreach (var item in items) text.AppendLine($"- {item}");
        text.AppendLine();
    }

    private static void AppendNumberedList(StringBuilder text, string heading, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        text.AppendLine($"## {heading}").AppendLine();
        for (var index = 0; index < items.Count; index++) text.AppendLine($"{index + 1}. {items[index]}");
        text.AppendLine();
    }

    private static void AppendOptional(StringBuilder text, string heading, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        text.AppendLine($"## {heading}").AppendLine().AppendLine(value.Trim()).AppendLine();
    }

    private static int NextNumber(string directory)
        => Directory.EnumerateFiles(directory, "Bug*.md", SearchOption.TopDirectoryOnly)
            .Select(path => BugFile().Match(Path.GetFileName(path)))
            .Where(match => match.Success && int.TryParse(match.Groups[1].Value, out _))
            .Select(match => int.Parse(match.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max() + 1;

    private static string Slug(string value)
    {
        var slug = new StringBuilder();
        var separator = false;
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                if (separator && slug.Length > 0) slug.Append('-');
                slug.Append(character);
                separator = false;
            }
            else separator = true;
            if (slug.Length >= 60) break;
        }
        return slug.Length == 0 ? "finding" : slug.ToString().TrimEnd('-');
    }

    private static string? NormalizeSeverity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Medium";
        return value.Trim().ToLowerInvariant() switch
        {
            "low" => "Low",
            "medium" => "Medium",
            "high" => "High",
            "critical" => "Critical",
            _ => null,
        };
    }

    private static IReadOnlyList<string> Strings(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()?.Trim())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Take(20)
                .ToArray()
            : Array.Empty<string>();

    [GeneratedRegex(@"^Bug(\d+)-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BugFile();
}

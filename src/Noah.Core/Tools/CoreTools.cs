using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Core.Context;
using Noah.Sdk.Context;
using Noah.Sdk.Tools;

namespace Noah.Core.Tools;

/// <summary>
/// Built-in tool: progressive disclosure of skill instructions. The catalog is
/// always in the system layer, but the full SKILL.md is only loaded when the
/// model explicitly asks for it via this tool.
/// </summary>
public sealed class SkillLoadTool : ITool
{
    private readonly ISkillProvider _skills;

    public SkillLoadTool(ISkillProvider skills)
    {
        _skills = skills;
    }

    public ToolSchema Schema { get; } = new(
        "skill_load",
        "Loads the full instructions for a named skill. Call when the task matches a skill in the catalog.",
        JsonDocument.Parse("""
            {"type":"object","properties":{"name":{"type":"string","description":"The skill name to load."}},"required":["name"]}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var name = arguments.GetProperty("name").GetString();
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult.Fail("The 'name' argument is required.");

        var instructions = await _skills.GetInstructionsAsync(name, ct).ConfigureAwait(false);
        if (instructions is null)
            return ToolResult.Fail($"Skill '{name}' was not found. Check the catalog for available skills.");

        return ToolResult.Ok($"Skill '{name}' loaded:\n\n{instructions}");
    }
}

/// <summary>Built-in tool: current UTC time.</summary>
public sealed class NowTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "util_now",
        "Returns the current UTC timestamp. Use when the task depends on the clock.",
        JsonDocument.Parse("""{"type":"object","properties":{}}"""));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
        => Task.FromResult(ToolResult.Ok(new { utc = DateTimeOffset.UtcNow.ToString("O") }));
}
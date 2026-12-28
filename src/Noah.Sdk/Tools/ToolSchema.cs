using System.Text.Json;

namespace Noah.Sdk.Tools;

/// <summary>
/// The standard input/output schema for a tool. Descriptions are kept lazy and
/// compact so the model only pays for tools that are registered.
/// </summary>
public sealed record ToolSchema(
    string Name,
    string Description,
    JsonDocument? Parameters = null)
{
    public static ToolSchema NoArgs(string name, string description) => new(name, description);
}
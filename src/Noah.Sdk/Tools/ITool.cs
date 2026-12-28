using System.Text.Json;

namespace Noah.Sdk.Tools;

/// <summary>
/// A tool exposed to the model. Tools are the only way the model touches the
/// host environment; every tool registers a structured JSON schema.
/// </summary>
public interface ITool
{
    ToolSchema Schema { get; }

    Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct);
}
using System.Text.Json;

namespace Noah.Sdk.Models;

public enum MessageRole { System, User, Assistant, Tool }

/// <summary>
/// A structured tool invocation emitted by the model.
/// </summary>
public sealed record ToolCallInfo(string Id, string Name, JsonElement Arguments)
{
    public string ArgumentsJson => Arguments.GetRawText();
}

/// <summary>
/// Provider-agnostic chat message. The LLM provider layer is responsible for
/// translating this into each vendor's wire format and back.
/// </summary>
public sealed record ChatMessage(
    MessageRole Role,
    string? Content = null,
    IReadOnlyList<ToolCallInfo>? ToolCalls = null,
    string? ToolCallId = null,
    string? Name = null,
    bool Synthetic = false,
    string? FinishReason = null,
    int? InputTokens = null,
    int? OutputTokens = null,
    int? CachedTokens = null)
{
    /// <summary>Milliseconds from sending the request to the first output: mostly reading the prompt.</summary>
    public int? ReadMs { get; init; }

    /// <summary>Milliseconds from the first output to the last.</summary>
    public int? WriteMs { get; init; }

    public static ChatMessage System(string content) => new(MessageRole.System, content);

    public static ChatMessage User(string content) => new(MessageRole.User, content);

    public static ChatMessage Assistant(string? content, IReadOnlyList<ToolCallInfo>? toolCalls = null)
        => new(MessageRole.Assistant, content, toolCalls);

    public static ChatMessage Tool(string result, string toolCallId, string name)
        => new(MessageRole.Tool, result, ToolCallId: toolCallId, Name: name);
}
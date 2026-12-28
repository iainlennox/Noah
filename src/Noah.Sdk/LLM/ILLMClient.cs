using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Sdk.LLM;

public sealed record ChatRequest(
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolSchema> Tools,
    LlmProviderOptions Options,
    Action<string>? OnRawChunk = null);

/// <summary>A provider-neutral fragment of a tool call while it is being generated.</summary>
public sealed record ToolCallDeltaInfo(
    int Index,
    string? Id = null,
    string? NameDelta = null,
    string? ArgumentsDelta = null);

/// <summary>Streaming delta delivered to the <c>streamFn</c> boundary.</summary>
public sealed record AssistantDelta(
    string? ContentDelta = null,
    ToolCallInfo? ToolCall = null,
    string? ReasoningDelta = null,
    ToolCallDeltaInfo? ToolCallDelta = null);

/// <summary>
/// The single streaming boundary between the agent loop and a model provider.
/// Implementations translate <see cref="ChatMessage"/> into the vendor wire
/// format and emit deltas through <c>onDelta</c> as tokens stream in.
/// </summary>
public interface ILLMClient
{
    string DisplayName { get; }

    Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct);
}

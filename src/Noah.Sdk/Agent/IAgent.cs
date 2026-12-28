using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Sdk.Agent;

public enum AgentEventKind
{
    SessionStart,
    InitialPrompt,
    ModelRequest,
    ModelDelta,
    ModelReasoning,
    ModelMessage,
    ToolCall,
    ToolResult,
    Compaction,
    SessionShutdown,
    Error,
    ProviderChunk,
    TurnStats,
    ToolCallDelta,
}

public sealed record ToolResultInfo(string ToolName, string Text, bool IsError, string? ToolCallId = null);

public sealed record AgentEvent(
    AgentEventKind Kind,
    string? Text = null,
    ToolCallInfo? ToolCall = null,
    ToolResultInfo? ToolResult = null,
    ChatMessage? Message = null,
    ToolCallDeltaInfo? ToolCallDelta = null);

public sealed record AgentResponse(string Text, int MessageCount, bool Ok = true, string? Error = null);

/// <summary>
/// SDK-mode surface: run the harness programmatically as a library.
/// </summary>
public interface IAgent
{
    string Model { get; }

    IReadOnlyList<ToolSchema> Tools { get; }

    IDisposable Subscribe(Action<AgentEvent> observer);

    Task<AgentResponse> SendAsync(string userMessage, CancellationToken ct = default);

    Task<AgentResponse> SendAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct = default);

    void CancelCurrent();
}

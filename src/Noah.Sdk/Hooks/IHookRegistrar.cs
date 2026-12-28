using System.Text.Json;
using Noah.Sdk.Models;

namespace Noah.Sdk.Hooks;

/// <summary>
/// Lifecycle hooks. Handlers run synchronously inside the agent loop and may
/// intercept the payload before it continues downstream.
/// </summary>
public delegate Task<TArgs> HookHandler<TArgs>(TArgs args, CancellationToken ct) where TArgs : class;

public sealed record SessionStartArgs(string SessionId, string WorkingDirectory);

public sealed record SessionShutdownArgs(string SessionId);

public sealed record ToolCallArgs(string ToolName, JsonElement Arguments, IServiceProvider Services);

public sealed class ToolResultArgs
{
    public string ToolName { get; init; }

    public string ResultText { get; set; }

    public bool IsError { get; set; }

    public ToolResultArgs(string toolName, string resultText, bool isError)
    {
        ToolName = toolName;
        ResultText = resultText;
        IsError = isError;
    }
}

public interface IHookRegistrar
{
    void OnSessionStart(HookHandler<SessionStartArgs> handler);
    void OnSessionShutdown(HookHandler<SessionShutdownArgs> handler);
    void OnToolCall(HookHandler<ToolCallArgs> handler);
    void OnToolResult(HookHandler<ToolResultArgs> handler);
}
using Noah.Sdk.Hooks;

namespace Noah.Core.Hooks;

/// <summary>
/// Collects lifecycle hook handlers and dispatches them synchronously inside
/// the agent loop so each handler can intercept its payload in order.
/// </summary>
public sealed class HookCollection : IHookRegistrar
{
    private readonly List<HookHandler<SessionStartArgs>> _sessionStart = new();
    private readonly List<HookHandler<SessionShutdownArgs>> _sessionShutdown = new();
    private readonly List<HookHandler<ToolCallArgs>> _toolCall = new();
    private readonly List<HookHandler<ToolResultArgs>> _toolResult = new();

    public void OnSessionStart(HookHandler<SessionStartArgs> handler) => _sessionStart.Add(handler);
    public void OnSessionShutdown(HookHandler<SessionShutdownArgs> handler) => _sessionShutdown.Add(handler);
    public void OnToolCall(HookHandler<ToolCallArgs> handler) => _toolCall.Add(handler);
    public void OnToolResult(HookHandler<ToolResultArgs> handler) => _toolResult.Add(handler);

    public async Task<SessionStartArgs> DispatchSessionStartAsync(SessionStartArgs args, CancellationToken ct)
    {
        foreach (var h in _sessionStart) args = await h(args, ct).ConfigureAwait(false);
        return args;
    }

    public async Task<SessionShutdownArgs> DispatchSessionShutdownAsync(SessionShutdownArgs args, CancellationToken ct)
    {
        foreach (var h in _sessionShutdown) args = await h(args, ct).ConfigureAwait(false);
        return args;
    }

    public async Task<ToolCallArgs> DispatchToolCallAsync(ToolCallArgs args, CancellationToken ct)
    {
        foreach (var h in _toolCall) args = await h(args, ct).ConfigureAwait(false);
        return args;
    }

    public async Task<ToolResultArgs> DispatchToolResultAsync(ToolResultArgs args, CancellationToken ct)
    {
        foreach (var h in _toolResult) args = await h(args, ct).ConfigureAwait(false);
        return args;
    }
}
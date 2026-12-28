using Noah.Core.Engine;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

internal sealed class FakeLlm : ILLMClient
{
    private readonly Queue<Func<ChatRequest, ChatMessage>> _script = new();

    public string DisplayName => "fake";

    public List<ChatRequest> Requests { get; } = new();

    public List<AssistantDelta> Deltas { get; } = new();

    public void Enqueue(ChatMessage message) => _script.Enqueue(_ => message);

    public void Enqueue(Func<ChatRequest, ChatMessage> builder) => _script.Enqueue(builder);

    public void EnqueueException(Exception exception) => _script.Enqueue(_ => throw exception);

    public async Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct)
    {
        Requests.Add(request);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        foreach (var delta in Deltas) onDelta?.Invoke(delta);
        return _script.TryDequeue(out var builder) ? builder(request) : ChatMessage.Assistant("EOF");
    }
}

internal static class TestAgentFactory
{
    public static Agent Create(
        FakeLlm llm,
        string? workingDirectory = null,
        LlmProviderOptions? options = null)
    {
        options ??= new LlmProviderOptions { Model = "test-model", MaxTokens = 256 };
        return new AgentBuilder
        {
            WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory(),
            LlmClient = llm,
            Options = options,
            PreferSummarizingCompactor = false,
            SessionFilePath = null,
        }.Build();
    }

    public static ToolCallInfo Call(string name, string argumentsJson, string? id = null)
        => new(id ?? Guid.NewGuid().ToString("N"), name, Noah.Sdk.Json.NoahJson.Parse(argumentsJson));
}

using System.Text.Json;
using Noah.Core.Engine;
using Noah.Sdk.Agent;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class AgentLoopTests
{
    [Fact]
    public async Task StartNewSession_ClearsHistoryAndRotatesRuntimeIdentity()
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant("first reply"));
        await using var agent = TestAgentFactory.Create(llm);
        await agent.SendAsync("first prompt", CancellationToken.None);
        var oldSessionId = agent.SessionId;
        var events = new List<AgentEvent>();
        using var _ = agent.Subscribe(events.Add);

        var newSessionId = await agent.StartNewSessionAsync(CancellationToken.None);

        Assert.NotEqual(oldSessionId, newSessionId);
        Assert.Equal(newSessionId, agent.SessionId);
        Assert.Empty(agent.Tree.Linearize());
        Assert.Equal(1, agent.Tree.NodeCount);
        Assert.Contains(events, e => e.Kind == AgentEventKind.SessionShutdown && e.Text == oldSessionId);
        Assert.Contains(events, e => e.Kind == AgentEventKind.SessionStart && e.Text == newSessionId);
    }

    [Fact]
    public async Task SimpleReply_ReturnsModelText()
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant("hello from the model"));
        await using var agent = TestAgentFactory.Create(llm);

        var response = await agent.SendAsync("hi", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal("hello from the model", response.Text);
        Assert.Equal(2, response.MessageCount);
    }

    [Fact]
    public async Task SetMaxTokens_AppliesToTheNextModelRequest()
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant("initialized"));
        await using var agent = TestAgentFactory.Create(llm);

        agent.SetMaxTokens(64);
        await agent.SendAsync("initialize", CancellationToken.None);

        Assert.Equal(64, Assert.Single(llm.Requests).Options.MaxTokens);
        Assert.Equal(64, agent.Options.MaxTokens);
    }

    [Fact]
    public async Task ToolCall_IsExecutedAndResultDelivered()
    {
        var llm = new FakeLlm();
        var tool = new RecordingTool();
        var agent = TestAgentFactory.Create(llm);
        agent.Tools.Register(tool);

        var call = TestAgentFactory.Call("recording_echo", """{"value":"ping"}""");
        llm.Enqueue(ChatMessage.Assistant(null, new[] { call }));
        llm.Enqueue(ChatMessage.Assistant("done"));

        var response = await agent.SendAsync("run tool", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Single(tool.Invocations);
        Assert.Equal("ping", tool.LastValue);
        Assert.Equal(2, llm.Requests.Count);

        // Second request must include the tool result message.
        var toolResult = llm.Requests[^1].Messages.Single(m => m.Role == MessageRole.Tool);
        Assert.Equal(call.Id, toolResult.ToolCallId);
        Assert.Contains("echoed: ping", toolResult.Content);
        Assert.Equal("done", response.Text);
    }

    [Fact]
    public async Task UnknownTool_ProducesErrorResult()
    {
        var llm = new FakeLlm();
        var agent = TestAgentFactory.Create(llm);
        var call = TestAgentFactory.Call("no.such.tool", "{}");
        llm.Enqueue(ChatMessage.Assistant(null, new[] { call }));
        llm.Enqueue(ChatMessage.Assistant("ok"));

        var response = await agent.SendAsync("go", CancellationToken.None);

        Assert.True(response.Ok);
        var toolMessage = llm.Requests[^1].Messages.Single(m => m.Role == MessageRole.Tool);
        Assert.Contains("is not registered", toolMessage.Content);
        Assert.Equal("ok", response.Text);
    }

    [Fact]
    public async Task EmptyToolName_IsSanitizedBeforeHistoryReuse()
    {
        var llm = new FakeLlm();
        var agent = TestAgentFactory.Create(llm);
        // The model emits a tool call with an empty name (provider flake).
        var call = new ToolCallInfo("bad-id", "", Noah.Sdk.Json.NoahJson.Parse("{}"));
        llm.Enqueue(ChatMessage.Assistant(null, new[] { call }));
        llm.Enqueue(ChatMessage.Assistant("recovered"));

        var response = await agent.SendAsync("go", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal("recovered", response.Text);
        // The stored assistant message must carry a schema-safe tool name so the
        // next request does not 400 on an empty function.name.
        var stored = llm.Requests[^1].Messages.Single(m => m.Role == MessageRole.Assistant && m.ToolCalls is not null);
        Assert.Equal("_invalid_tool_call", stored.ToolCalls![0].Name);
        var toolMessage = llm.Requests[^1].Messages.Single(m => m.Role == MessageRole.Tool && m.ToolCallId == "bad-id");
        Assert.Contains("is not registered", toolMessage.Content);
    }

    [Fact]
    public async Task Loop_IsCappedAfterMaxIterations()
    {
        var events = new List<AgentEvent>();
        var llm = new FakeLlm();
        var agent = TestAgentFactory.Create(llm);
        agent.MaxIterations = 3;
        agent.Tools.Register(new RecordingTool());
        using var _ = agent.Subscribe(events.Add);
        // The fake always asks for the same tool again -> an endless tool loop.
        for (var i = 0; i < agent.MaxIterations; i++)
            llm.Enqueue(ChatMessage.Assistant(null, new[] { TestAgentFactory.Call("recording_echo", """{"value":"x"}""") }));

        var response = await agent.SendAsync("hello", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Contains("Stopped after 3", response.Text);
        Assert.Equal(3, llm.Requests.Count);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ModelMessage && e.Text == response.Text);
        Assert.Equal(response.Text, agent.Tree.Linearize()[^1].Content);
    }

    [Fact]
    public async Task CancelCurrent_ReturnsCancelledResponse()
    {
        var llm = new FakeLlm();
        var agent = TestAgentFactory.Create(llm);
        var call = TestAgentFactory.Call("recording_slow", "{}");
        llm.Enqueue(ChatMessage.Assistant(null, new[] { call }));
        agent.Tools.Register(new SlowTool());

        var send = agent.SendAsync("go", CancellationToken.None);
        await Task.Delay(200);
        agent.CancelCurrent();

        var response = await send;
        Assert.False(response.Ok);
    }

    [Fact]
    public async Task EmptyTruncatedResponse_RetriesWithLargerTemporaryAllowance()
    {
        var events = new List<AgentEvent>();
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length", OutputTokens: 256));
        llm.Enqueue(ChatMessage.Assistant("completed after retry"));
        await using var agent = TestAgentFactory.Create(llm);
        using var _ = agent.Subscribe(events.Add);

        var response = await agent.SendAsync("build an address book", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal("completed after retry", response.Text);
        Assert.Equal([256, 512], llm.Requests.Select(request => request.Options.MaxTokens));
        Assert.Equal(256, agent.Options.MaxTokens);
        Assert.Contains(events, e => e.Kind == AgentEventKind.TurnStats
                                     && e.Text!.Contains("retrying at 512", StringComparison.Ordinal));
        Assert.Contains(events, e => e.Kind == AgentEventKind.ModelMessage && e.Text == response.Text);
    }

    [Fact]
    public async Task EmptyTruncatedResponse_StopsAfterConfiguredRetries()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length"));
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length"));
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length"));
        await using var agent = TestAgentFactory.Create(llm);

        var response = await agent.SendAsync("build an address book", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Contains("1024-token output limit", response.Text);
        Assert.Contains("after 3 attempt(s)", response.Text);
        Assert.Equal([256, 512, 1024], llm.Requests.Select(request => request.Options.MaxTokens));
    }

    [Fact]
    public async Task EmptyTruncatedResponse_DoesNotExceedConfiguredCeiling()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length"));
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "length"));
        await using var agent = TestAgentFactory.Create(llm, options: new LlmProviderOptions
        {
            Model = "test-model",
            MaxTokens = 256,
            MaxAutoOutputTokens = 384,
            MaxOutputRetries = 5,
        });

        var response = await agent.SendAsync("build an address book", CancellationToken.None);

        Assert.Contains("384-token output limit", response.Text);
        Assert.Equal([256, 384], llm.Requests.Select(request => request.Options.MaxTokens));
    }

    [Fact]
    public async Task TruncatedPartialReply_IsNotRetried()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, "partial answer", FinishReason: "length"));
        await using var agent = TestAgentFactory.Create(llm);

        var response = await agent.SendAsync("hello", CancellationToken.None);

        Assert.Equal("partial answer", response.Text);
        Assert.Single(llm.Requests);
    }

    [Fact]
    public async Task EmptyResponse_IsReportedNotSilent()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "stop"));
        await using var agent = TestAgentFactory.Create(llm);

        var response = await agent.SendAsync("hello", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Contains("empty response", response.Text);
    }

    [Fact]
    public async Task EmptyStopAfterToolResults_RetriesOnceWithSyntheticContinuation()
    {
        var llm = new FakeLlm();
        var tool = new RecordingTool();
        var call = TestAgentFactory.Call("recording_echo", """{"value":"evidence"}""");
        llm.Enqueue(ChatMessage.Assistant(null, [call]));
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, FinishReason: "stop"));
        llm.Enqueue(ChatMessage.Assistant("continued after the provider hiccup"));
        await using var agent = TestAgentFactory.Create(llm);
        agent.Tools.Register(tool);

        var response = await agent.SendAsync("inspect and continue", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal("continued after the provider hiccup", response.Text);
        Assert.Equal(3, llm.Requests.Count);
        Assert.Contains(llm.Requests[2].Messages, message =>
            message.Role == MessageRole.User
            && message.Synthetic
            && message.Content!.StartsWith("Continue from the tool results", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Events_StreamThroughSubscription()
    {
        var events = new List<AgentEvent>();
        var llm = new FakeLlm();
        llm.Deltas.Add(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
            0, "call-1", "fs_write", "{\"path\":")));
        llm.Enqueue(ChatMessage.Assistant("streamed"));
        await using var agent = TestAgentFactory.Create(llm);
        using var _ = agent.Subscribe(events.Add);

        await agent.SendAsync("hello", CancellationToken.None);

        Assert.Contains(events, e => e.Kind == AgentEventKind.InitialPrompt);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolCallDelta
                                     && e.ToolCallDelta?.NameDelta == "fs_write");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ModelMessage && e.Text == "streamed");
    }
}

internal sealed class RecordingTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "recording_echo",
        "Echoes the value argument for tests.",
        JsonDocument.Parse("""{"type":"object","properties":{"value":{"type":"string"}},"required":["value"]}"""));

    public List<string> Invocations { get; } = new();
    public string? LastValue { get; private set; }

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        Invocations.Add(arguments.GetRawText());
        LastValue = arguments.GetProperty("value").GetString();
        return Task.FromResult(ToolResult.Ok($"echoed: {LastValue}"));
    }
}

internal sealed class SlowTool : ITool
{
    public ToolSchema Schema { get; } = new("recording_slow", "Blocks until cancelled.");

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        await Task.Delay(60_000, ct).ConfigureAwait(false);
        return ToolResult.Ok("done");
    }
}

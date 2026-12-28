using System.Net;
using Noah.Core.Context;
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Sdk.Agent;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

/// <summary>Failures an unattended run has to survive without losing its work.</summary>
public sealed class AgentResilienceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-resilience-{Guid.NewGuid():N}");
    private readonly FakeLlm _llm = new();

    public AgentResilienceTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Agent CreateAgent(int retries = 3)
    {
        var agent = TestAgentFactory.Create(_llm, _directory);
        agent.TransientRetryDelays = Enumerable.Repeat(TimeSpan.Zero, retries).ToList();
        agent.Tools.Register(new RecordingTool());
        return agent;
    }

    private void EnqueueEcho(string value) => _llm.Enqueue(ChatMessage.Assistant(
        null, [TestAgentFactory.Call("recording_echo", $$"""{"value":"{{value}}"}""")]));

    public static TheoryData<Exception> PassingProblems => new()
    {
        new HttpRequestException("connection refused"),
        new IOException("connection reset"),
        new LlmProviderException(HttpStatusCode.ServiceUnavailable, "loading model"),
        new LlmProviderException(HttpStatusCode.InternalServerError, "Compute error."),
        new TaskCanceledException("timeout", new TimeoutException()),
    };

    [Theory]
    [MemberData(nameof(PassingProblems))]
    public async Task PassingProblem_IsRetriedAndReported(Exception problem)
    {
        await using var agent = CreateAgent();
        var notes = new List<string?>();
        using var _ = agent.Subscribe(e => { if (e.Kind == AgentEventKind.TurnStats) notes.Add(e.Text); });
        _llm.EnqueueException(problem);
        _llm.Enqueue(ChatMessage.Assistant("back"));

        var response = await agent.SendAsync("go");

        Assert.True(response.Ok);
        Assert.Equal("back", response.Text);
        Assert.Contains("Trying again", Assert.Single(notes));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task LastingProblem_IsNotRetried(HttpStatusCode status)
    {
        await using var agent = CreateAgent();
        _llm.EnqueueException(new LlmProviderException(status, "no"));

        var response = await agent.SendAsync("go");

        Assert.False(response.Ok);
        Assert.Single(_llm.Requests);
    }

    [Fact]
    public async Task RetriesAreBounded()
    {
        await using var agent = CreateAgent(retries: 2);
        for (var i = 0; i < 9; i++) _llm.EnqueueException(new HttpRequestException("down"));

        var response = await agent.SendAsync("go");

        Assert.False(response.Ok);
        Assert.Equal(3, _llm.Requests.Count);
    }

    [Fact]
    public async Task RepeatedTimeouts_AreRetriedOnceAndNotCalledCancelled()
    {
        await using var agent = CreateAgent();
        for (var i = 0; i < 9; i++) _llm.EnqueueException(new TaskCanceledException());

        var response = await agent.SendAsync("go");

        Assert.Equal(2, _llm.Requests.Count);
        Assert.Contains("time limit", response.Error);
    }

    [Fact]
    public async Task Cancelling_StopsTheWaitBetweenRetries()
    {
        await using var agent = CreateAgent();
        agent.TransientRetryDelays = [TimeSpan.FromMinutes(5)];
        using var _ = agent.Subscribe(e => { if (e.Kind == AgentEventKind.TurnStats) agent.CancelCurrent(); });
        _llm.EnqueueException(new HttpRequestException("down"));

        var response = await agent.SendAsync("go").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(response.Ok);
        Assert.Single(_llm.Requests);
    }

    [Fact]
    public async Task FinishedSteps_AreInTheTreeWhileTheTurnRuns_AndAfterItFails()
    {
        await using var agent = CreateAgent(retries: 0);
        EnqueueEcho("one");
        var during = -1;
        _llm.Enqueue(_ =>
        {
            during = agent.Tree.Linearize().Count;
            return ChatMessage.Assistant(null, [TestAgentFactory.Call("recording_echo", """{"value":"two"}""")]);
        });
        _llm.EnqueueException(new HttpRequestException("down"));

        var response = await agent.SendAsync("go");

        Assert.False(response.Ok);
        Assert.Equal(3, during);
        var kept = agent.Tree.Linearize();
        Assert.Equal(
            [MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.Assistant, MessageRole.Tool],
            kept.Select(m => m.Role));
        Assert.Equal(2, agent.Tree.NodeCount);

        _llm.Enqueue(ChatMessage.Assistant("carried on"));
        await agent.SendAsync("continue");
        Assert.Contains(_llm.Requests[^1].Messages, m => m.Content == "echoed: two");
    }

    [Fact]
    public async Task ACompleteTurn_IsStoredOnceInOneNode()
    {
        await using var agent = CreateAgent();
        EnqueueEcho("one");
        _llm.Enqueue(ChatMessage.Assistant("done"));

        await agent.SendAsync("go");

        Assert.Equal(["go", null, "echoed: one", "done"], agent.Tree.Linearize().Select(m => m.Content));
        Assert.Equal(2, agent.Tree.NodeCount);
    }

    [Fact]
    public async Task AFailedFirstRequest_LeavesNoTrace()
    {
        await using var agent = CreateAgent(retries: 0);
        _llm.EnqueueException(new HttpRequestException("down"));

        await agent.SendAsync("go");

        Assert.Empty(agent.Tree.Linearize());
    }

    [Theory]
    [InlineData("length", """{"raw":"{\"value\":\"half"}""", "cut off at the 256-token limit")]
    [InlineData("length", "{}", "cut off at the 256-token limit")]
    [InlineData("tool_calls", """{"raw":"{oops"}""", "not valid JSON")]
    public async Task UnusableArguments_AreExplained(string finishReason, string arguments, string expected)
    {
        await using var agent = CreateAgent();
        _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null,
            [TestAgentFactory.Call("recording_echo", arguments)], FinishReason: finishReason));
        _llm.Enqueue(ChatMessage.Assistant("ok"));

        await agent.SendAsync("go");

        Assert.Contains(expected, _llm.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task ACompleteCallInACutOffReply_StillRuns()
    {
        await using var agent = CreateAgent();
        _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null,
            [TestAgentFactory.Call("recording_echo", """{"value":"whole"}""")], FinishReason: "length"));
        _llm.Enqueue(ChatMessage.Assistant("ok"));

        await agent.SendAsync("go");

        Assert.Equal("echoed: whole", _llm.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public void ADamagedSessionFile_IsKept()
    {
        var path = Path.Combine(_directory, "session.json");
        File.WriteAllText(path, "{\"version\":1,\"nodes\":[");
        var store = new SessionFileStore(path);

        Assert.Null(store.TryLoad());
        store.Save(new SessionTree());

        Assert.StartsWith("{\"version\":1,\"nodes\":[", File.ReadAllText(store.DamagedCopyPath!));
        Assert.NotNull(new SessionFileStore(path).TryLoad());
        Assert.False(File.Exists(path + ".tmp"));
    }

    // A second turn starts from the whole saved conversation, not the condensed one.
    [Fact]
    public async Task ALongSavedConversation_IsShortenedToFitTheSummaryRequest()
    {
        const int limit = 32_768;
        const int maxTokens = 3_072;
        var engine = new ContextEngine(null, null) { ContextWindowTokens = limit };
        engine.SetModelLimit(limit);
        engine.AddCompactor(new SummarizingCompactor(_llm, new LlmProviderOptions { Model = "small", MaxTokens = maxTokens, ContextLimit = limit }));
        _llm.Enqueue(ChatMessage.Assistant("Built FIRSTWIDGET."));
        var history = new List<ChatMessage> { ChatMessage.User("Do task 1.") };
        for (var i = 0; i < 80; i++)
        {
            var call = TestAgentFactory.Call("fs_read", $$"""{"path":"file{{i}}.cs"}""");
            history.Add(ChatMessage.Assistant(null, [call]));
            history.Add(ChatMessage.Tool($"content {i} " + new string('x', 8_000), call.Id, "fs_read"));
        }
        history.Add(ChatMessage.User("Carry on."));

        var compacted = await engine.TryCompactAsync(history, [], maxTokens, CancellationToken.None);

        var request = Assert.Single(_llm.Requests);
        Assert.True(TokenEstimator.Estimate(request.Messages) + maxTokens < limit);
        Assert.Contains("file0.cs", request.Messages[^1].Content);
        Assert.Contains("file60.cs", request.Messages[^1].Content);
        Assert.Contains(compacted!, m => m.Content?.Contains("FIRSTWIDGET") == true);
    }

    [Fact]
    public async Task AFailedSummary_IsMentionedToTheModel()
    {
        var compactor = new SummarizingCompactor(_llm, new LlmProviderOptions { Model = "small" });
        _llm.EnqueueException(new HttpRequestException("offline"));
        var history = Enumerable.Range(0, 10).Select(i => ChatMessage.User($"message {i}")).ToList();

        var compacted = await compactor.CompactAsync(history, CancellationToken.None);

        Assert.Contains("could not be summarized: offline", compacted[0].Content);
        Assert.Equal("message 9", compacted[^1].Content);
    }
}

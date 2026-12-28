using Noah.Core.Context;
using Noah.Core.Engine;
using Noah.Extensions.Builtin;
using Noah.Extensions.Builtin.Tasks;
using Noah.Sdk.Extensions;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

/// <summary>Work a slow local model should not be asked to do twice.</summary>
public sealed class ModelTimeTests : IDisposable
{
    private const int Limit = 8_192;
    private const int MaxOutput = 512;
    private const string Check = "echo ran >> .noah/runs.txt";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-modeltime-{Guid.NewGuid():N}");
    private readonly FakeLlm _llm = new();

    public ModelTimeTests() => Directory.CreateDirectory(Path.Combine(_directory, ".noah"));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static LlmProviderOptions Small => new() { Model = "small", MaxTokens = MaxOutput, ContextLimit = Limit };

    private static bool AsksForSummary(ChatRequest request) => request.Messages[^1].Content?.Contains("Condense the conversation above") == true;

    private static bool AsksForTranscriptSummary(ChatRequest request) => request.Messages[0].Content?.StartsWith("Condense the following") == true;

    private static List<ChatMessage> LongHistory(string? repeated = null)
    {
        var history = new List<ChatMessage> { ChatMessage.User("Do task 1.") };
        for (var i = 0; i < 14; i++)
        {
            var call = TestAgentFactory.Call("read", "{}", $"call-{i}");
            history.Add(ChatMessage.Assistant(null, [call]));
            history.Add(ChatMessage.Tool(i < 2 && repeated is not null ? repeated : $"result {i} " + new string('x', 2_400), call.Id, "read"));
        }
        return history;
    }

    private ContextEngine Engine(Func<ILLMClient>? active = null)
    {
        var engine = new ContextEngine(null, null) { SystemOverride = "Be brief.", ContextWindowTokens = Limit };
        engine.SetModelLimit(Limit);
        engine.AddCompactor(new SummarizingCompactor(_llm, Small) { ActiveClient = active });
        return engine;
    }

    private static readonly ToolSchema[] Tools = [new("read", "Reads.", null)];

    [Fact]
    public async Task Summary_ContinuesTheConversationTheModelHasAlreadyRead()
    {
        _llm.Enqueue(ChatMessage.Assistant("SUMMARY"));
        var history = LongHistory(repeated: "same " + new string('y', 1_000));

        var compacted = await Engine().TryCompactAsync(history, Tools, MaxOutput, CancellationToken.None);

        var request = Assert.Single(_llm.Requests);
        Assert.True(AsksForSummary(request));
        Assert.Same(Tools, request.Tools);
        Assert.Contains("do not repeat it", request.Messages[^1].Content);
        Assert.Equal("Be brief.", request.Messages[0].Content);
        // Exactly as sent before, including the result that was repeated later.
        var sent = request.Messages.Skip(1).SkipLast(1).ToList();
        Assert.Equal(history.Take(sent.Count), sent);
        Assert.StartsWith("same", sent[2].Content);
        Assert.Contains("SUMMARY", compacted![0].Content);
        // Everything the model was not asked to condense is still there.
        Assert.Equal(history.Skip(sent.Count), compacted.Skip(2));
    }

    [Fact]
    public async Task Summary_UsesATranscriptWhenTheModelRefusesOrCallsATool()
    {
        foreach (var first in new Func<ChatRequest, ChatMessage>[]
        {
            _ => throw new LlmProviderException(System.Net.HttpStatusCode.BadRequest, "too long"),
            _ => ChatMessage.Assistant(null, [TestAgentFactory.Call("read", "{}")]),
        })
        {
            _llm.Requests.Clear();
            _llm.Enqueue(first);
            _llm.Enqueue(ChatMessage.Assistant("SUMMARY"));

            var compacted = await Engine().TryCompactAsync(LongHistory(), Tools, MaxOutput, CancellationToken.None);

            Assert.Equal(2, _llm.Requests.Count);
            Assert.True(AsksForTranscriptSummary(_llm.Requests[1]));
            Assert.Contains("SUMMARY", compacted![0].Content);
        }
    }

    [Fact]
    public async Task Summary_UsesATranscriptAfterSwitchingModels()
    {
        _llm.Enqueue(ChatMessage.Assistant("SUMMARY"));

        await Engine(() => new FakeLlm()).TryCompactAsync(LongHistory(), Tools, MaxOutput, CancellationToken.None);

        Assert.True(AsksForTranscriptSummary(Assert.Single(_llm.Requests)));
    }

    [Fact]
    public async Task CondensedConversation_IsKeptForTheNextTurnAndSavedInFull()
    {
        await using var agent = new AgentBuilder { WorkingDirectory = _directory, LlmClient = _llm, Options = Small, ContextWindowTokens = Limit }.Build();
        agent.Context.SystemOverride = "Be brief.";
        agent.Tools.Register(new BigTool());
        var summaries = 0;
        var steps = 0;
        ChatMessage Reply(ChatRequest request)
        {
            if (AsksForSummary(request) || AsksForTranscriptSummary(request)) return ChatMessage.Assistant($"SUMMARY {++summaries}");
            return ++steps % 12 == 0
                ? ChatMessage.Assistant("Paused.")
                : ChatMessage.Assistant(null, [TestAgentFactory.Call("big", "{}")]);
        }
        for (var i = 0; i < 200; i++) _llm.Enqueue(Reply);

        await agent.SendAsync("Do task 1.");
        var before = summaries;
        Assert.True(before > 0);
        _llm.Requests.Clear();
        await agent.SendAsync("Carry on.");

        // The next turn starts from the summary, not from everything that led to it.
        Assert.False(AsksForTranscriptSummary(_llm.Requests[0]));
        Assert.Contains(_llm.Requests[0].Messages, m => m.Content?.Contains($"SUMMARY {before}") == true);
        Assert.Equal("Carry on.", _llm.Requests.First(r => !AsksForSummary(r)).Messages.Last(m => m.Role == MessageRole.User).Content);
        Assert.Equal(22, agent.Tree.Linearize().Count(m => m.Role == MessageRole.Tool));

        // Going back to an earlier point uses what was said there.
        agent.Branch(agent.Tree.RootId);
        _llm.Requests.Clear();
        await agent.SendAsync("Start over.");
        Assert.DoesNotContain(_llm.Requests[0].Messages, m => m.Content?.Contains("SUMMARY") == true);
    }

    [Fact]
    public async Task ReplyTimes_AreRecordedWithTheMessage()
    {
        _llm.Deltas.Add(new AssistantDelta(ContentDelta: "Hi"));
        _llm.Enqueue(ChatMessage.Assistant("Hi") with { InputTokens = 10, OutputTokens = 2 });
        await using var agent = TestAgentFactory.Create(_llm, _directory);

        await agent.SendAsync("Hello");

        var reply = Noah.Core.Sessions.SessionTree.Deserialize(agent.Tree.Serialize()).Linearize()[^1];
        Assert.NotNull(reply.ReadMs);
        Assert.NotNull(reply.WriteMs);
    }

    [Fact]
    public void ModelSpeed_CountsOnlyNewTokensAndTimedReplies()
    {
        var speed = ModelSpeed.Of([
            ChatMessage.User("Hello"),
            ChatMessage.Assistant("a") with { InputTokens = 3_000, CachedTokens = 1_000, OutputTokens = 100, ReadMs = 10_000, WriteMs = 5_000 },
            ChatMessage.Assistant("b") with { InputTokens = 500, CachedTokens = 3_000, OutputTokens = 60 },
        ])!;

        Assert.Equal((2_500, 160), (speed.Read, speed.Written));
        Assert.Equal(200, speed.ReadPerSecond);
        Assert.Equal(20, speed.WrittenPerSecond);
        Assert.Null(ModelSpeed.Of([ChatMessage.Assistant("no usage")]));
    }

    private int CheckRuns => File.Exists(Path.Combine(_directory, ".noah", "runs.txt"))
        ? File.ReadAllLines(Path.Combine(_directory, ".noah", "runs.txt")).Length : 0;

    private async Task<bool> RunThenComplete(
        string command, string? cwd = null, Action? between = null, bool passed = true, bool reuse = true, string check = Check)
    {
        File.WriteAllText(Path.Combine(_directory, "spec.md"), "- [ ] 1. First\n");
        var run = TaskRun.Create(_directory, "spec.md", check, auto: true);
        run.Begin(run.Next!);
        run.BeginTurn();
        var arguments = NoahJson.Parse(NoahJson.Serialize(new { command, cwd }));
        await run.NoteCheckStartedAsync(new ToolCallArgs("shell_exec", arguments, null!), CancellationToken.None);
        await run.NoteCheckPassedAsync(new ToolResultArgs("shell_exec", passed ? "exit code 0\nPassed." : "exit code 1", false), CancellationToken.None);
        between?.Invoke();
        var runs = CheckRuns;
        Assert.True((await run.CompleteAsync("Done.", CancellationToken.None, reuse)).Completed);
        return CheckRuns > runs;
    }

    [Fact]
    public async Task PassedCheck_IsNotRepeatedWhenNothingHasChanged()
    {
        Assert.False(await RunThenComplete(Check));
        Assert.False(await RunThenComplete($"cd \"{_directory}\" && {Check} 2>&1", cwd: _directory));
        Assert.Equal(!OperatingSystem.IsMacOS(), await RunThenComplete($"{Check} 2>&1 | tail -20"));
    }

    [Fact]
    public async Task PassedCheck_IsRepeatedInEveryOtherCase()
    {
        Assert.True(await RunThenComplete(Check, passed: false));
        Assert.True(await RunThenComplete(Check, reuse: false));
        Assert.True(await RunThenComplete(Check, between: () => File.WriteAllText(Path.Combine(_directory, "new.txt"), "x")));
        Assert.True(await RunThenComplete($"{Check} 8"));
        // Here the shell reports only that tail worked.
        Assert.True(await RunThenComplete($"{Check} $(echo 1) | tail -5", check: $"{Check} $(echo 1)"));
        Assert.True(await RunThenComplete($"{Check} || true"));
        Assert.True(await RunThenComplete($"{Check}; true"));
        Assert.True(await RunThenComplete($"{Check} | head -5"));
        Assert.True(await RunThenComplete($"cd .. && {Check}"));
        Assert.True(await RunThenComplete(Check, cwd: Path.GetTempPath()));
    }

    [Fact]
    public async Task CompletingATask_EndsTheTurnWithItsSummary()
    {
        File.WriteAllText(Path.Combine(_directory, "spec.md"), "- [ ] 1. First\n");
        await using var agent = TestAgentFactory.Create(_llm, _directory);
        var run = TaskRun.Create(_directory, "spec.md", null, auto: true);
        run.Begin(run.Next!);
        agent.Tools.Register(new TaskCompleteTool(run));
        _llm.Enqueue(ChatMessage.Assistant(null, [TestAgentFactory.Call("task_complete", """{"summary":"Built the page."}""")]));

        var response = await agent.SendAsync("Do task 1.");

        Assert.Equal("Built the page.", response.Text);
        Assert.Single(_llm.Requests);
        Assert.Equal("Built the page.", agent.Tree.Linearize()[^1].Content);
        Assert.True(run.Items[0].Done);
    }

    private sealed class BigTool : ITool
    {
        private int _count;

        public ToolSchema Schema { get; } = new("big", "Returns a lot.", null);

        public Task<ToolResult> ExecuteAsync(ToolContext context, System.Text.Json.JsonElement arguments, CancellationToken ct)
            => Task.FromResult(ToolResult.Ok($"result {++_count} " + new string('x', 3_000)));
    }
}

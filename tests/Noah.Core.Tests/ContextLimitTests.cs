using Noah.Cli;
using Noah.Core.Context;
using Noah.Core.Engine;
using Noah.Sdk.Agent;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class ContextLimitTests
{
    [Fact]
    public void WorkflowIncrease_IsCappedByModelLimit_AndRestoredForLargerModel()
    {
        var engine = new ContextEngine(null, null) { ContextWindowTokens = 12_000 };
        engine.SetModelLimit(32_768);

        Assert.Equal(32_768, engine.IncreaseTo(256_000));
        Assert.Equal(32_768, engine.ContextWindowTokens);

        engine.SetModelLimit(null);
        Assert.Equal(256_000, engine.ContextWindowTokens);
    }

    [Fact]
    public async Task Agent_KeepsRequestsWithinLimit_AfterWorkflowRaisesWindow()
    {
        const int limit = 16_000;
        var llm = new FakeLlm();
        await using var agent = TestAgentFactory.Create(
            llm, options: new LlmProviderOptions { Model = "small", MaxTokens = 1_000, ContextLimit = limit });
        agent.Context.IncreaseTo(256_000);
        var compactions = 0;
        using var _ = agent.Subscribe(e => { if (e.Kind == AgentEventKind.Compaction) compactions++; });

        for (var i = 0; i < 12; i++)
            await agent.SendAsync($"question {i} " + new string('x', 8_000), CancellationToken.None);

        Assert.True(compactions > 0);
        Assert.All(llm.Requests, r => Assert.True(
            TokenEstimator.Estimate(r.Messages) + TokenEstimator.Estimate(r.Tools) + 1_000 <= limit));
        Assert.Contains("question 11", llm.Requests[^1].Messages[^1].Content);
    }

    [Fact]
    public async Task ReportedUsage_TriggersCompactionTheEstimateWouldMiss()
    {
        var engine = new ContextEngine(null, null);
        engine.SetModelLimit(8_000);
        engine.AddCompactor(new HalvingCompactor());
        var history = Enumerable.Range(0, 10).Select(_ => ChatMessage.User(new string('x', 2_000))).ToList();
        IReadOnlyList<ToolSchema> tools = [];

        Assert.Null(await engine.TryCompactAsync(history, tools, 500, CancellationToken.None));

        engine.ObserveUsage(history, tools, (int)TokenEstimator.Estimate(history) * 2);
        var compacted = await engine.TryCompactAsync(history, tools, 500, CancellationToken.None);

        Assert.NotNull(compacted);
        Assert.True(compacted.Count < history.Count);
    }

    [Fact]
    public async Task SingleOversizedMessage_IsNeverCompactedAway()
    {
        var engine = new ContextEngine(null, null);
        engine.SetModelLimit(1_000);
        engine.AddCompactor(new TruncationCompactor());

        Assert.Null(await engine.TryCompactAsync(
            [ChatMessage.User(new string('x', 50_000))], [], 100, CancellationToken.None));
    }

    [Fact]
    public void Estimator_CountsDigitsAndNonLatinTextAsDense_ButKeepsProseRatio()
    {
        // Measured: Qwen4 counts about 23 tokens for each of these lines.
        const string row = "a line 105: item 88 is stored on shelf 7 in room 11\n";
        Assert.InRange(TokenEstimator.Estimate(row), 18, 28);
        Assert.Equal(10, TokenEstimator.Estimate(new string('x', 40)));
        Assert.Equal(4, TokenEstimator.Estimate("日本語字"));
    }

    [Fact]
    public void Timeout_UsesDefaultThenConfigThenCommandLine()
    {
        WithConfig("""{"timeoutSeconds":600}""", path =>
        {
            Assert.Equal(TimeSpan.FromSeconds(120), CliOptions.Parse([]).ResolveProviderOptions().Timeout);
            Assert.Equal(TimeSpan.FromSeconds(600),
                CliOptions.Parse(["--config", path]).ResolveProviderOptions().Timeout);
            Assert.Equal(TimeSpan.FromSeconds(30),
                CliOptions.Parse(["--config", path, "--timeout", "30"]).ResolveProviderOptions().Timeout);
        });
    }

    [Fact]
    public void ContextLimit_ResolvesPerModel_AndIsNotInheritedByOtherModels()
    {
        WithConfig("""
            {"model":"local","contextLimit":32768,"models":{
              "warm":{"temperature":1},"cloud":{"model":"big"},"short":"other",
              "tiny":{"model":"tiny","contextLimit":8192}}}
            """, path =>
        {
            var set = CliOptions.Parse(["--config", path]).ResolveModelProfiles();
            Assert.Equal(32_768, set.Default.ContextLimit);
            Assert.Equal(32_768, set.Profiles["warm"].ContextLimit);
            Assert.Null(set.Profiles["cloud"].ContextLimit);
            Assert.Null(set.Profiles["short"].ContextLimit);
            Assert.Equal(8_192, set.Profiles["tiny"].ContextLimit);
            Assert.Equal(16_384, CliOptions.Parse(["--config", path, "--context-limit", "16384"])
                .ResolveProviderOptions().ContextLimit);
        });
    }

    private static void WithConfig(string json, Action<string> assert)
    {
        var path = Path.Combine(Path.GetTempPath(), $"noah-limit-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try { assert(path); }
        finally { File.Delete(path); }
    }

    private sealed class HalvingCompactor : Noah.Sdk.Context.IContextCompactor
    {
        public string Name => "halve";
        public bool ShouldCompact(IReadOnlyList<ChatMessage> messages, long estimatedTokens, long limitTokens) => true;
        public Task<IReadOnlyList<ChatMessage>> CompactAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ChatMessage>>(messages.Skip(messages.Count / 2).ToList());
    }
}

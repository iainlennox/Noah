using Noah.Cli;
using Noah.Sdk.Agent;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public class ContextUsageTests
{
    [Fact]
    public async Task Agent_EstimatesDuringARequest_ThenUsesTheReportedCount()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, "one", InputTokens: 5_000, OutputTokens: 200, CachedTokens: 4_000));
        llm.Enqueue(ChatMessage.Assistant("no usage reported"));
        await using var agent = TestAgentFactory.Create(llm);
        var duringRequest = new List<ContextUsage?>();
        using var _ = agent.Subscribe(e => { if (e.Kind == AgentEventKind.ModelRequest) duringRequest.Add(agent.ContextUsage); });
        Assert.Null(agent.ContextUsage);

        await agent.SendAsync("first", CancellationToken.None);
        Assert.Equal(new ContextUsage(5_200, false), agent.ContextUsage);

        await agent.SendAsync("second", CancellationToken.None);
        Assert.True(agent.ContextUsage!.Estimated);
        Assert.All(duringRequest, usage => Assert.True(usage is { Estimated: true, Tokens: > 0 }));

        await agent.StartNewSessionAsync(CancellationToken.None);
        Assert.Null(agent.ContextUsage);
    }

    [Fact]
    public async Task Agent_AddsCachedTokens_WhenTheProviderLeavesThemOut()
    {
        var llm = new FakeLlm();
        llm.Enqueue(new ChatMessage(MessageRole.Assistant, "one", InputTokens: 50, OutputTokens: 10, CachedTokens: 4_000));
        await using var agent = TestAgentFactory.Create(llm);

        await agent.SendAsync("first", CancellationToken.None);

        Assert.Equal(4_060, agent.ContextUsage!.Tokens);
    }

    [Fact]
    public void Header_ShowsTokensAndShare()
    {
        Assert.Equal("\u2014", TuiApp.FormatContextUsage(null));
        Assert.Equal(string.Empty, TuiApp.ContextShare(null, 32_768));
        Assert.Equal("18.9k", TuiApp.FormatContextUsage(new ContextUsage(18_887, false)));
        Assert.Equal("~18.9k", TuiApp.FormatContextUsage(new ContextUsage(18_887, true)));
        Assert.Equal(" (58%)", TuiApp.ContextShare(new ContextUsage(18_887, false), 32_768));
    }
}

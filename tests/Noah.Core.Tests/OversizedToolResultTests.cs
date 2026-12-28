using System.Text.Json;
using Noah.Core.Context;
using Noah.Sdk.Agent;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class OversizedToolResultTests
{
    private const int Limit = 32_768;
    private const int MaxOutput = 3_072;

    // Shaped like the build log that overflowed: long analyzer paths, error last.
    private static readonly string BuildLog = "BUILD STARTED\n" +
        string.Concat(Enumerable.Range(0, 1_500).Select(i =>
            $"/analyzer:/Users/me/.dotnet/packs/Microsoft.AspNetCore.App.Ref/10.0.16/analyzers/dotnet/cs/Part{i}.dll\n")) +
        "error CS0246: The type 'WebApplicationFactory<>' could not be found";

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task HugeToolOutput_NeverExceedsTheLimit(int callsInOneStep)
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant(null,
            Enumerable.Range(0, callsInOneStep).Select(i => TestAgentFactory.Call("build", "{}", $"c{i}")).ToArray()));
        llm.Enqueue(ChatMessage.Assistant("fixed"));
        await using var agent = TestAgentFactory.Create(
            llm, options: new LlmProviderOptions { Model = "small", MaxTokens = MaxOutput, ContextLimit = Limit });
        agent.Tools.Register(new BuildTool());
        var shown = new List<string>();
        using var _ = agent.Subscribe(e => { if (e.Kind == AgentEventKind.ToolResult) shown.Add(e.ToolResult!.Text); });

        var response = await agent.SendAsync("build it", CancellationToken.None);

        Assert.True(response.Ok, response.Error);
        Assert.All(llm.Requests, r => Assert.True(
            TokenEstimator.Estimate(r.Messages) + TokenEstimator.Estimate(r.Tools) + MaxOutput <= Limit));
        var results = llm.Requests[^1].Messages.Where(m => m.Role == MessageRole.Tool).ToList();
        Assert.Equal(callsInOneStep, results.Count);
        Assert.Contains("error CS0246", results[^1].Content);
        Assert.Contains("characters omitted", results[^1].Content);
        Assert.All(shown, text => Assert.Contains("Part750.dll", text));
    }

    [Fact]
    public void Results_AreUnchanged_WhenTheyFitOrTheLimitIsUnknown()
    {
        var engine = new ContextEngine(null, null);
        Assert.Same(BuildLog, engine.FitToolResult(BuildLog));
        engine.SetModelLimit(Limit);
        Assert.Equal("small", engine.FitToolResult("small"));
        Assert.StartsWith("BUILD STARTED", engine.FitToolResult(BuildLog));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(5)]
    public void Trim_RespectsTheCap_AndNeverSplitsACharacterPair(int cap)
    {
        var trimmed = ToolResultTrimmer.Trim(string.Concat(Enumerable.Repeat("😀a", 5_000)), cap);
        Assert.True(cap == 5 || TokenEstimator.Estimate(trimmed) <= cap);
        Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(trimmed)));
    }

    private sealed class BuildTool : ITool
    {
        public ToolSchema Schema { get; } = new("build", "Builds.", JsonDocument.Parse("{\"type\":\"object\"}"));

        // Each log differs, so none is dropped as a repeat.
        private int _run;

        public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
            => Task.FromResult(ToolResult.Ok(BuildLog + $" (run {_run++})"));
    }
}

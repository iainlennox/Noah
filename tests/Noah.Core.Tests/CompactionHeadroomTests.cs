using Noah.Core.Context;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

/// <summary>
/// A compaction that only just fits is undone by the next tool result, and every
/// compaction makes a local model read its whole prompt again.
/// </summary>
public class CompactionHeadroomTests
{
    private const int Limit = 32_768;
    private const int MaxOutput = 3_072;
    private const string Request = "Do task 1.2 only, then stop.";

    [Fact]
    public async Task LongTask_CompactsRarely_AndKeepsTheRequestVerbatim()
    {
        var (engine, _) = CreateEngine(summaryLength: 4_000);
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        var compactedAt = new List<int>();

        for (var step = 0; step < 60; step++)
        {
            AddExchange(history, step, 4_000);
            var compacted = await engine.TryCompactAsync(history, [], MaxOutput, CancellationToken.None);
            if (compacted is null) continue;

            compactedAt.Add(step);
            history = compacted.ToList();
            Assert.True(await TotalAsync(engine, history) <= Limit * 0.6);
            Assert.Contains(history, m => m.Role == MessageRole.User && m.Content == Request);
            Assert.Contains(history, m => m.Content?.StartsWith($"result {step} ") == true);
            AssertNoOrphanedToolResults(history);
        }

        Assert.NotEmpty(compactedAt);
        Assert.All(compactedAt.Zip(compactedAt.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 8));
    }

    [Fact]
    public async Task RepeatedFileReads_AreDroppedWithoutAskingTheModel()
    {
        var (engine, llm) = CreateEngine(summaryLength: 400);
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        for (var i = 0; i < 6; i++) AddExchange(history, i, 20_000, "same file " + new string('x', 20_000));

        var compacted = await engine.TryCompactAsync(history, [], MaxOutput, CancellationToken.None);

        Assert.NotNull(compacted);
        Assert.Empty(llm.Requests);
        Assert.Equal(history.Count, compacted.Count);
        Assert.StartsWith("same file", compacted[^1].Content);
        Assert.Single(compacted, m => m.Content?.StartsWith("same file") == true);
        AssertNoOrphanedToolResults(compacted);
    }

    [Fact]
    public async Task LargeLatestResult_IsKeptAndNotSummarizedAgain()
    {
        var (engine, llm) = CreateEngine(summaryLength: 400);
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        for (var i = 0; i < 12; i++) AddExchange(history, i, 4_000);
        AddExchange(history, 12, 64_000);

        var compacted = await engine.TryCompactAsync(history, [], MaxOutput, CancellationToken.None);

        Assert.NotNull(compacted);
        Assert.Single(llm.Requests);
        Assert.StartsWith("result 12 ", compacted[^1].Content);
        AssertNoOrphanedToolResults(compacted);
        Assert.True(await TotalAsync(engine, compacted) + MaxOutput <= Limit);
    }

    [Fact]
    public async Task ParallelToolCalls_AreNeverSplit()
    {
        var (engine, _) = CreateEngine(summaryLength: 400);
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        for (var i = 0; i < 8; i++)
        {
            var calls = Enumerable.Range(0, 3).Select(n => TestAgentFactory.Call("read", "{}", $"{i}-{n}")).ToArray();
            history.Add(ChatMessage.Assistant(null, calls));
            history.AddRange(calls.Select(c => ChatMessage.Tool($"{c.Id} " + new string('x', 5_000), c.Id, "read")));
        }

        var compacted = await engine.TryCompactAsync(history, [], MaxOutput, CancellationToken.None);

        Assert.NotNull(compacted);
        AssertNoOrphanedToolResults(compacted);
        Assert.True(await TotalAsync(engine, compacted) <= Limit * 0.6);
    }

    [Fact]
    public async Task FailedSummary_StillKeepsTheRequest()
    {
        var (engine, llm) = CreateEngine(summaryLength: null);
        llm.EnqueueException(new HttpRequestException("offline"));
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        for (var i = 0; i < 30; i++) AddExchange(history, i, 4_000);

        var compacted = await engine.TryCompactAsync(history, [], MaxOutput, CancellationToken.None);

        Assert.NotNull(compacted);
        Assert.Contains(compacted, m => m.Content == Request);
        AssertNoOrphanedToolResults(compacted);
    }

    [Fact]
    public async Task Truncation_KeepsTheNewestResult_WhenItExceedsTheTarget()
    {
        var history = new List<ChatMessage> { ChatMessage.User(Request) };
        AddExchange(history, 0, 4_000);
        AddExchange(history, 1, 40_000);

        var compacted = await new TruncationCompactor().CompactAsync(history, 2_000, CancellationToken.None);

        Assert.StartsWith("result 1 ", compacted[^1].Content);
        AssertNoOrphanedToolResults(compacted);
    }

    private static (ContextEngine Engine, FakeLlm Llm) CreateEngine(int? summaryLength)
    {
        var llm = new FakeLlm();
        if (summaryLength is { } length)
            for (var i = 0; i < 100; i++) llm.Enqueue(ChatMessage.Assistant(new string('s', length)));
        // About the size of Noah's own instructions and tool schemas.
        var engine = new ContextEngine(null, null)
        {
            SystemOverride = new string('i', 24_000),
            ContextWindowTokens = Limit,
        };
        engine.SetModelLimit(Limit);
        engine.AddCompactor(new SummarizingCompactor(llm, new LlmProviderOptions { Model = "small", MaxTokens = MaxOutput }));
        return (engine, llm);
    }

    private static void AddExchange(List<ChatMessage> history, int step, int length, string? content = null)
    {
        var call = TestAgentFactory.Call("read", "{}", $"call-{step}");
        history.Add(ChatMessage.Assistant(null, [call]));
        history.Add(ChatMessage.Tool(content ?? $"result {step} " + new string('x', length), call.Id, "read"));
    }

    private static async Task<long> TotalAsync(ContextEngine engine, IReadOnlyList<ChatMessage> history)
        => TokenEstimator.Estimate((await engine.PrepareAsync(history, CancellationToken.None)).ToList());

    private static void AssertNoOrphanedToolResults(IReadOnlyList<ChatMessage> history)
    {
        var open = new HashSet<string>();
        foreach (var message in history)
        {
            foreach (var call in message.ToolCalls ?? []) open.Add(call.Id);
            if (message.Role == MessageRole.Tool) Assert.True(open.Remove(message.ToolCallId!));
        }
        Assert.Empty(open);
    }
}

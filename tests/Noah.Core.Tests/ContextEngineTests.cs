using Noah.Core.Context;
using Noah.Sdk.Context;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public class ContextEngineTests : IDisposable
{
    private readonly string _dir;

    public ContextEngineTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"irl-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void Write(string dir, string file, string content)
        => File.WriteAllText(Path.Combine(dir, file), content);

    [Fact]
    public async Task SystemLayer_IncludesProjectInstructionsAndSkills()
    {
        Write(_dir, "AGENTS.md", "# Rules\nAlways use tabs.");
        var skillsDir = Path.Combine(_dir, "skill-one");
        Directory.CreateDirectory(skillsDir);
        Write(skillsDir, "SKILL.md", "# One\nDo the thing in one step.");

        var project = ProjectInstructionLoader.Load(_dir);
        var skills = new SkillRegistry();
        skills.Add(new FileSystemSkillProvider(_dir));
        var engine = new ContextEngine(project, skills) { WorkingDirectory = _dir };

        var layer = await engine.BuildSystemLayerAsync(CancellationToken.None);

        Assert.Contains(layer, m => m.Role == MessageRole.System && m.Content!.Contains("Always use tabs"));
        Assert.Contains(layer, m => m.Role == MessageRole.System && m.Content!.Contains("skill-one"));
        Assert.Contains(layer, m => m.Role == MessageRole.System && m.Content!.Contains("You are Noah"));
        Assert.Contains(layer, m => m.Role == MessageRole.System && m.Content!.Contains(_dir));
    }

    [Fact]
    public async Task MinimalSystemPrompt_ContainsSarcasticAndConcisePersona()
    {
        var engine = new ContextEngine(null, null);
        var layer = await engine.BuildSystemLayerAsync(CancellationToken.None);

        var baseline = layer[0];
        Assert.Equal(MessageRole.System, baseline.Role);
        Assert.Contains("Sarcastic, sharp-witted, and direct", baseline.Content);
        Assert.Contains("take no shit", baseline.Content);
        Assert.Contains("Zero fluff, zero corporate cheerleading", baseline.Content);
        Assert.Contains("concise", baseline.Content);
    }

    [Fact]
    public void SkillCatalog_UsesFrontmatterDescription()
    {
        var skillsDir = Path.Combine(_dir, "business-central-debug");
        Directory.CreateDirectory(skillsDir);
        Write(skillsDir, "SKILL.md", """
            ---
            name: business-central-debug
            description: Investigate a reported Business Central problem before changing code.
            ---

            # Debug Business Central
            """);

        var skill = Assert.Single(new FileSystemSkillProvider(_dir).ListSkills());

        Assert.Equal("business-central-debug", skill.Name);
        Assert.Equal("Investigate a reported Business Central problem before changing code.", skill.Description);
    }

    [Fact]
    public async Task SystemOverride_ReplacesBaseline()
    {
        int count = 0;
        var engine = new ContextEngine(null, null);
        engine.SystemOverride = "Custom persona.";
        var layer = await engine.BuildSystemLayerAsync(CancellationToken.None);
        count = layer.Count;
        Assert.Single(layer);
        _ = count;
        Assert.Equal("Custom persona.", layer[0].Content);
    }

    [Fact]
    public async Task Prepare_AppliesTransformersBeforeHistory()
    {
        var engine = new ContextEngine(null, null);
        engine.AddTransformer(new InsertTransformer());
        var prepared = await engine.PrepareAsync(new[] { ChatMessage.User("hi") }, CancellationToken.None);

        Assert.Contains(prepared, m => m.Synthetic && m.Content == "RAG snippet");
        Assert.Contains(prepared, m => m.Content == "hi");
    }

    [Fact]
    public async Task TryCompact_ReturnsNull_UnderLimit()
    {
        var engine = new ContextEngine(null, null) { ContextWindowTokens = 1_000_000 };
        var history = new[] { ChatMessage.User(new string('x', 200)) };
        var result = await engine.TryCompactAsync(history, CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public void IncreaseTo_RaisesButNeverReducesContextWindow()
    {
        var engine = new ContextEngine(null, null) { ContextWindowTokens = 128_000 };

        Assert.Equal(512_000, engine.IncreaseTo(512_000));
        Assert.Equal(512_000, engine.IncreaseTo(256_000));
    }

    [Fact]
    public async Task TryCompact_Truncates_OverLimit()
    {
        var engine = new ContextEngine(null, null) { ContextWindowTokens = 1_000 };
        engine.AddCompactor(new TruncationCompactor());
        var history = Enumerable.Range(0, 50).Select(i => (ChatMessage)ChatMessage.User($"message {i} " + new string('x', 1000))).ToList();

        var result = await engine.TryCompactAsync(history, CancellationToken.None);
        Assert.NotNull(result);
        Assert.True(result.Count < history.Count);
        Assert.Contains(result, m => m.Synthetic && m.Content!.Contains("Compaction"));
    }

    [Fact]
    public async Task SummarizingCompactor_PreservesToolExchangeAtSplitBoundary()
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant("summary"));
        var compactor = new SummarizingCompactor(
            llm,
            new LlmProviderOptions { Model = "test-model" });
        var oldCall = TestAgentFactory.Call("inspect", "{}", "old-call");
        var calls = new[]
        {
            TestAgentFactory.Call("first", "{}", "call-1"),
            TestAgentFactory.Call("second", "{}", "call-2"),
        };
        var history = new[]
        {
            ChatMessage.User("old question"),
            ChatMessage.Assistant(null, new[] { oldCall }),
            ChatMessage.Tool("old tool result", "old-call", "inspect"),
            ChatMessage.Assistant("old answer"),
            ChatMessage.User("new question"),
            ChatMessage.Assistant(null, calls),
            ChatMessage.Tool("first result", "call-1", "first"),
            ChatMessage.Tool("second result", "call-2", "second"),
            ChatMessage.Assistant("working"),
            ChatMessage.User("continue"),
            ChatMessage.Assistant("more work"),
            ChatMessage.User("finish"),
        };

        var result = await compactor.CompactAsync(history, CancellationToken.None);

        Assert.True(result[0].Synthetic);
        Assert.Equal(MessageRole.Assistant, result[1].Role);
        Assert.Equal(2, result[1].ToolCalls!.Count);
        Assert.DoesNotContain(llm.Requests[0].Messages, m => m.Role == MessageRole.Tool);
        Assert.DoesNotContain(llm.Requests[0].Messages, m => m.ToolCalls is not null);
        Assert.Contains("old tool result", llm.Requests[0].Messages[1].Content);
    }

    [Fact]
    public async Task TruncationCompactor_DoesNotKeepOrphanedToolResults()
    {
        var call = TestAgentFactory.Call("large", "{}", "call-1");
        var history = new[]
        {
            ChatMessage.User(new string('x', 40_000)),
            ChatMessage.Assistant(null, new[] { call }),
            ChatMessage.Tool("result", "call-1", "large"),
        };

        var result = await new TruncationCompactor().CompactAsync(history, CancellationToken.None);

        var firstNonSynthetic = result.First(m => !m.Synthetic);
        Assert.Equal(MessageRole.Assistant, firstNonSynthetic.Role);
        Assert.NotNull(firstNonSynthetic.ToolCalls);
    }

    private sealed class InsertTransformer : IContextTransformer
    {
        public string Name => "test";

        public Task<IList<ChatMessage>> TransformAsync(IList<ChatMessage> messages, CancellationToken ct)
        {
            messages = messages.ToList();
            messages.Insert(0, ChatMessage.System("RAG snippet") with { Synthetic = true });
            return Task.FromResult(messages);
        }
    }
}

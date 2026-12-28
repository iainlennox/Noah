using System.Text.Json;
using Noah.Core.Diagnostics;
using Noah.Sdk.Agent;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public sealed class ActivityLoggerTests : IDisposable
{
    private readonly string _testDir;

    public ActivityLoggerTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"irl-activity-logger-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_testDir, recursive: true); } catch { }
    }

    [Fact]
    public void TextLogging_FormatsLifecyclePromptsToolsAndStats()
    {
        using var stringWriter = new StringWriter();
        using var logger = new ActivityLogger(stringWriter, ownsWriter: false, jsonl: false);

        logger.OnEvent(new AgentEvent(AgentEventKind.SessionStart, Text: "sess-123"));
        logger.OnEvent(new AgentEvent(AgentEventKind.InitialPrompt, Text: "Check active AL objects"));
        logger.OnEvent(new AgentEvent(AgentEventKind.ModelRequest, Text: "test-model"));
        logger.OnEvent(new AgentEvent(AgentEventKind.ModelReasoning, Text: "Need to scan "));
        logger.OnEvent(new AgentEvent(AgentEventKind.ModelReasoning, Text: "objects on disk."));

        var callArgs = JsonDocument.Parse("""{"kind":"codeunit","maxResults":10}""").RootElement;
        var toolCall = new ToolCallInfo("call-1", "al_objects", callArgs);
        logger.OnEvent(new AgentEvent(AgentEventKind.ToolCall, ToolCall: toolCall));

        var toolResult = new ToolResultInfo("al_objects", """{"count":1,"objects":[{"id":50100,"name":"Test"}]}""", false, "call-1");
        logger.OnEvent(new AgentEvent(AgentEventKind.ToolResult, ToolResult: toolResult));

        logger.OnEvent(new AgentEvent(AgentEventKind.ModelMessage, Text: "Found 1 codeunit: Test."));
        var chatMsg = ChatMessage.Assistant("Found 1 codeunit: Test.") with
        {
            FinishReason = "stop",
            InputTokens = 120,
            OutputTokens = 35,
            CachedTokens = 10,
        };
        logger.OnEvent(new AgentEvent(AgentEventKind.TurnStats, Message: chatMsg));
        logger.OnEvent(new AgentEvent(AgentEventKind.SessionShutdown, Text: "sess-123"));

        var output = stringWriter.ToString();

        Assert.Contains("SESSION STARTED", output);
        Assert.Contains("Session ID: sess-123", output);
        Assert.Contains("USER PROMPT:", output);
        Assert.Contains("Check active AL objects", output);
        Assert.Contains("[MODEL_REQUEST] test-model", output);
        Assert.Contains("[REASONING]", output);
        Assert.Contains("Need to scan objects on disk.", output);
        Assert.Contains("[TOOL_CALL] al_objects (id: call-1)", output);
        Assert.Contains("\"kind\": \"codeunit\"", output);
        Assert.Contains("[TOOL_RESULT] al_objects (id: call-1) [SUCCESS]", output);
        Assert.Contains("\"id\": 50100", output);
        Assert.Contains("[ASSISTANT]", output);
        Assert.Contains("Found 1 codeunit: Test.", output);
        Assert.Contains("[TURN_STATS] in_tokens: 120 | out_tokens: 35 | cached_tokens: 10 | finish: stop", output);
        Assert.Contains("SESSION ENDED", output);
    }

    [Fact]
    public void JsonlLogging_EmitsValidJsonLinesForEvents()
    {
        using var stringWriter = new StringWriter();
        using var logger = new ActivityLogger(stringWriter, ownsWriter: false, jsonl: true);

        logger.OnEvent(new AgentEvent(AgentEventKind.SessionStart, Text: "sess-jsonl"));
        logger.OnEvent(new AgentEvent(AgentEventKind.InitialPrompt, Text: "List tables"));

        var callArgs = JsonDocument.Parse("""{"kind":"table"}""").RootElement;
        var toolCall = new ToolCallInfo("call-2", "al_objects", callArgs);
        logger.OnEvent(new AgentEvent(AgentEventKind.ToolCall, ToolCall: toolCall));

        var toolResult = new ToolResultInfo("al_objects", "[]", false, "call-2");
        logger.OnEvent(new AgentEvent(AgentEventKind.ToolResult, ToolResult: toolResult));

        logger.OnEvent(new AgentEvent(AgentEventKind.ModelMessage, Text: "No tables found."));

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);

        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.TryGetProperty("kind", out var kindProp));
            Assert.True(doc.RootElement.TryGetProperty("ts", out var tsProp));
        }

        using var callDoc = JsonDocument.Parse(lines[2]);
        Assert.Equal("tool_call", callDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("al_objects", callDoc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("call-2", callDoc.RootElement.GetProperty("id").GetString());

        using var resultDoc = JsonDocument.Parse(lines[3]);
        Assert.Equal("tool_result", resultDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("al_objects", resultDoc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("call-2", resultDoc.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public void Attach_CreatesFileAndAppendsEvents()
    {
        var logFile = Path.Combine(_testDir, "test.log");
        var fakeAgent = new FakeAgent();

        using (var logger = ActivityLogger.Attach(fakeAgent, logFile))
        {
            fakeAgent.Raise(new AgentEvent(AgentEventKind.InitialPrompt, Text: "First turn"));
        }

        Assert.True(File.Exists(logFile));
        var content1 = File.ReadAllText(logFile);
        Assert.Contains("First turn", content1);

        using (var logger2 = ActivityLogger.Attach(fakeAgent, logFile))
        {
            fakeAgent.Raise(new AgentEvent(AgentEventKind.InitialPrompt, Text: "Second turn"));
        }

        var content2 = File.ReadAllText(logFile);
        Assert.Contains("First turn", content2);
        Assert.Contains("Second turn", content2);
    }

    private sealed class FakeAgent : IAgent
    {
        private readonly List<Action<AgentEvent>> _observers = new();

        public string Model => "fake";
        public IReadOnlyList<ToolSchema> Tools => Array.Empty<ToolSchema>();

        public void CancelCurrent() { }

        public IDisposable Subscribe(Action<AgentEvent> observer)
        {
            _observers.Add(observer);
            return new Unsub(() => _observers.Remove(observer));
        }

        public void Raise(AgentEvent e)
        {
            foreach (var obs in _observers.ToArray())
                obs(e);
        }

        public Task<AgentResponse> SendAsync(string userMessage, CancellationToken ct = default)
            => Task.FromResult(new AgentResponse("ok", 1));

        public Task<AgentResponse> SendAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
            => Task.FromResult(new AgentResponse("ok", 1));

        private sealed class Unsub(Action act) : IDisposable
        {
            public void Dispose() => act();
        }
    }
}

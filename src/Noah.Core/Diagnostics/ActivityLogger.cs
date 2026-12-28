using System.Text;
using System.Text.Json;
using Noah.Sdk.Agent;
using Noah.Sdk.Json;

namespace Noah.Core.Diagnostics;

/// <summary>
/// Observability sink that logs the stream of LLM prompts, reasoning, tool calls,
/// tool results, model messages and turn statistics to a file or stream.
/// Supports human-readable timestamped text logs and machine-readable JSONL.
/// </summary>
public sealed class ActivityLogger : IDisposable
{
    private readonly TextWriter _writer;
    private readonly bool _ownsWriter;
    private readonly bool _jsonl;
    private readonly string? _filePath;
    private readonly object _sync = new();
    private readonly StringBuilder _reasoningBuffer = new();
    private IDisposable? _subscription;
    private bool _disposed;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
    };

    public string? FilePath => _filePath;
    public bool IsJsonl => _jsonl;

    public ActivityLogger(TextWriter writer, bool ownsWriter = false, bool jsonl = false, string? filePath = null)
    {
        _writer = writer;
        _ownsWriter = ownsWriter;
        _jsonl = jsonl;
        _filePath = filePath;
    }

    /// <summary>
    /// Attaches an activity logger to the agent, creating directory structure if needed.
    /// Format defaults to human-readable structured text, or JSONL when <paramref name="filePath"/> ends with .jsonl.
    /// </summary>
    public static ActivityLogger Attach(IAgent agent, string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var jsonl = fullPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        var logger = new ActivityLogger(writer, ownsWriter: true, jsonl: jsonl, filePath: fullPath);
        logger._subscription = agent.Subscribe(logger.OnEvent);
        return logger;
    }

    public void OnEvent(AgentEvent e)
    {
        lock (_sync)
        {
            if (_disposed) return;

            try
            {
                if (_jsonl)
                {
                    WriteJsonl(e);
                }
                else
                {
                    WriteText(e);
                }
                _writer.Flush();
            }
            catch
            {
                // Logging must never crash the agent loop.
            }
        }
    }

    private void WriteText(AgentEvent e)
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

        switch (e.Kind)
        {
            case AgentEventKind.SessionStart:
                FlushReasoningText();
                _writer.WriteLine();
                _writer.WriteLine("================================================================================");
                _writer.WriteLine($"[{now}] SESSION STARTED");
                if (e.Text is not null) _writer.WriteLine($"Session ID: {e.Text}");
                _writer.WriteLine("================================================================================");
                break;

            case AgentEventKind.SessionShutdown:
                FlushReasoningText();
                _writer.WriteLine();
                _writer.WriteLine("================================================================================");
                _writer.WriteLine($"[{now}] SESSION ENDED");
                if (e.Text is not null) _writer.WriteLine($"Session ID: {e.Text}");
                _writer.WriteLine("================================================================================");
                break;

            case AgentEventKind.InitialPrompt when e.Text is not null:
                FlushReasoningText();
                _writer.WriteLine();
                _writer.WriteLine("--------------------------------------------------------------------------------");
                _writer.WriteLine($"[{now}] USER PROMPT:");
                _writer.WriteLine(e.Text);
                _writer.WriteLine("--------------------------------------------------------------------------------");
                break;

            case AgentEventKind.ModelRequest when e.Text is not null:
                FlushReasoningText();
                _writer.WriteLine($"[{now}] [MODEL_REQUEST] {e.Text}");
                break;

            case AgentEventKind.ModelReasoning when e.Text is not null:
                _reasoningBuffer.Append(e.Text);
                break;

            case AgentEventKind.ToolCall when e.ToolCall is not null:
                FlushReasoningText();
                _writer.WriteLine();
                _writer.WriteLine($"[{now}] [TOOL_CALL] {e.ToolCall.Name} (id: {e.ToolCall.Id})");
                _writer.WriteLine("  Arguments:");
                _writer.WriteLine(Indent(FormatJson(e.ToolCall.ArgumentsJson), "    "));
                break;

            case AgentEventKind.ToolResult when e.ToolResult is not null:
                _writer.WriteLine();
                var status = e.ToolResult.IsError ? "ERROR" : "SUCCESS";
                var callId = e.ToolResult.ToolCallId is not null ? $" (id: {e.ToolResult.ToolCallId})" : string.Empty;
                _writer.WriteLine($"[{now}] [TOOL_RESULT] {e.ToolResult.ToolName}{callId} [{status}]");
                _writer.WriteLine("  Output:");
                _writer.WriteLine(Indent(FormatJson(e.ToolResult.Text), "    "));
                break;

            case AgentEventKind.ModelMessage when e.Text is not null:
                FlushReasoningText();
                _writer.WriteLine();
                _writer.WriteLine($"[{now}] [ASSISTANT]");
                _writer.WriteLine(e.Text);
                break;

            case AgentEventKind.TurnStats when e.Message is not null:
                _writer.WriteLine($"[{now}] [TURN_STATS] in_tokens: {e.Message.InputTokens} | out_tokens: {e.Message.OutputTokens} | cached_tokens: {e.Message.CachedTokens} | finish: {e.Message.FinishReason}");
                break;

            case AgentEventKind.Compaction when e.Text is not null:
                _writer.WriteLine($"[{now}] [COMPACTION] {e.Text}");
                break;

            case AgentEventKind.Error when e.Text is not null:
                _writer.WriteLine($"[{now}] [ERROR] {e.Text}");
                break;
        }
    }

    private void FlushReasoningText()
    {
        if (_reasoningBuffer.Length == 0) return;
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
        _writer.WriteLine();
        _writer.WriteLine($"[{now}] [REASONING]");
        _writer.WriteLine(Indent(_reasoningBuffer.ToString().Trim(), "  "));
        _reasoningBuffer.Clear();
    }

    private void WriteJsonl(AgentEvent e)
    {
        object payload = e.Kind switch
        {
            AgentEventKind.SessionStart => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "session_start",
                sessionId = e.Text,
            },
            AgentEventKind.SessionShutdown => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "session_shutdown",
                sessionId = e.Text,
            },
            AgentEventKind.InitialPrompt => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "prompt",
                text = e.Text,
            },
            AgentEventKind.ModelRequest => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "model_request",
                model = e.Text,
            },
            AgentEventKind.ModelReasoning => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "reasoning_delta",
                delta = e.Text,
            },
            AgentEventKind.ToolCall when e.ToolCall is not null => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "tool_call",
                tool = e.ToolCall.Name,
                id = e.ToolCall.Id,
                arguments = TryParseJson(e.ToolCall.ArgumentsJson),
            },
            AgentEventKind.ToolResult when e.ToolResult is not null => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "tool_result",
                tool = e.ToolResult.ToolName,
                id = e.ToolResult.ToolCallId,
                isError = e.ToolResult.IsError,
                result = e.ToolResult.Text,
            },
            AgentEventKind.ModelMessage => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "assistant",
                text = e.Text,
            },
            AgentEventKind.TurnStats when e.Message is not null => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "turn_stats",
                finishReason = e.Message.FinishReason,
                inputTokens = e.Message.InputTokens,
                outputTokens = e.Message.OutputTokens,
                cachedTokens = e.Message.CachedTokens,
            },
            AgentEventKind.Compaction => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "compaction",
                text = e.Text,
            },
            AgentEventKind.Error => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "error",
                message = e.Text,
            },
            _ => new
            {
                ts = DateTimeOffset.UtcNow,
                kind = e.Kind.ToString().ToLowerInvariant(),
                text = e.Text,
            },
        };

        _writer.WriteLine(NoahJson.Serialize(payload));
    }

    private static object TryParseJson(string json)
    {
        try
        {
            return JsonDocument.Parse(json).RootElement.Clone();
        }
        catch
        {
            return json;
        }
    }

    private static string FormatJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, IndentedJsonOptions);
        }
        catch
        {
            return raw;
        }
    }

    private static string Indent(string text, string prefix)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length + lines.Length * prefix.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            sb.Append(prefix).Append(line);
            if (i < lines.Length - 1) sb.AppendLine();
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            if (!_jsonl)
                FlushReasoningText();

            _subscription?.Dispose();
            if (_ownsWriter)
                _writer.Dispose();
        }
    }
}

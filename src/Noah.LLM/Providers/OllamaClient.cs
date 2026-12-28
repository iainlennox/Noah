using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.LLM;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.LLM.Providers;

/// <summary>
/// Native Ollama <c>/api/chat</c> client. Uses Ollama's own wire format rather
/// than the OpenAI-compat layer, which for local qwen/gemma models can drop the
/// tool name mid-stream. Tool calls arrive whole: <c>function.name</c> plus
/// <c>function.arguments</c> as a JSON object, so names survive.
/// </summary>
public sealed class OllamaClient : ILLMClient
{
    private readonly HttpClient _http;
    private readonly LlmProviderOptions _opts;

    public OllamaClient(LlmProviderOptions opts, HttpClient? http = null)
    {
        _opts = opts;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
    }

    public string DisplayName => $"{_opts.Model} (ollama /api/chat)";

    public async Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct)
    {
        var url = (_opts.BaseUrl ?? "http://localhost:11434").TrimEnd('/') + "/api/chat";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        ProviderHeaders.Apply(httpRequest, _opts);
        httpRequest.Content = new StringContent(BuildPayload(request), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new LlmProviderException(response.StatusCode, Text.Truncate(error, 800));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await ReadStreamAsync(request, onDelta, reader, ct).ConfigureAwait(false);
    }

    private string BuildPayload(ChatRequest request)
    {
        var json = new JsonObject
        {
            ["model"] = _opts.Model,
            ["stream"] = true,
            ["options"] = new JsonObject { ["num_predict"] = request.Options.MaxTokens },
        };
        if (_opts.Temperature is { } temperature) json["temperature"] = temperature;

        var messages = new JsonArray();
        foreach (var message in request.Messages) messages.Add(ChatCompletionsClient.ToWireMessage(message));
        json["messages"] = messages;

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools) tools.Add(ChatCompletionsClient.ToWireTool(tool));
            json["tools"] = tools;
        }

        return json.ToJsonString(NoahJson.Options);
    }

    private static async Task<ChatMessage> ReadStreamAsync(ChatRequest request, Action<AssistantDelta>? onDelta, StreamReader reader, CancellationToken ct)
    {
        var content = new StringBuilder();
        var toolCalls = new Dictionary<int, (string id, string name, StringBuilder args)>();
        string? finishReason = null;
        int? promptTokens = null;
        int? completionTokens = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            request.OnRawChunk?.Invoke(line);

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw StreamError.From(error);

            if (root.TryGetProperty("prompt_eval_count", out var promptEl) && promptEl.ValueKind == JsonValueKind.Number)
                promptTokens = promptEl.GetInt32();
            if (root.TryGetProperty("eval_count", out var evalEl) && evalEl.ValueKind == JsonValueKind.Number)
                completionTokens = evalEl.GetInt32();
            if (root.TryGetProperty("done_reason", out var doneReason) && doneReason.ValueKind == JsonValueKind.String
                && doneReason.GetString() is { Length: > 0 } reason)
                finishReason = reason;
            if (root.TryGetProperty("done", out var done) && done.GetBoolean()) break;
            if (!root.TryGetProperty("message", out var message)) continue;

            if (message.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind == JsonValueKind.String
                && contentElement.GetString() is { Length: > 0 } text)
            {
                content.Append(text);
                onDelta?.Invoke(new AssistantDelta(ContentDelta: text));
            }

            if (message.TryGetProperty("thinking", out var thinkingElement)
                && thinkingElement.ValueKind == JsonValueKind.String
                && thinkingElement.GetString() is { Length: > 0 } thinking)
            {
                onDelta?.Invoke(new AssistantDelta(ReasoningDelta: thinking));
            }

            if (!message.TryGetProperty("tool_calls", out var calls)) continue;
            foreach (var call in calls.EnumerateArray())
            {
                if (!call.TryGetProperty("function", out var function)) continue;
                var index = function.TryGetProperty("index", out var indexElement)
                    ? indexElement.GetInt32()
                    : toolCalls.Count;
                var id = call.TryGetProperty("id", out var idElement)
                    ? idElement.GetString() ?? string.Empty
                    : string.Empty;
                var name = function.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                var argsRaw = function.TryGetProperty("arguments", out var argsElement)
                    ? argsElement.GetRawText()
                    : "{}";

                if (!toolCalls.TryGetValue(index, out var entry))
                {
                    entry = (id, name, new StringBuilder());
                    toolCalls[index] = entry;
                }
                if (entry.args.Length == 0)
                {
                    entry.args.Append(argsRaw);
                    onDelta?.Invoke(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
                        index, id, name, argsRaw)));
                }
            }
        }

        var finalCalls = toolCalls
            .OrderBy(kv => kv.Key)
            .Select(kv => new ToolCallInfo(kv.Value.id, kv.Value.name, ParseArguments(kv.Value.args)))
            .ToList();

        return new ChatMessage(
            MessageRole.Assistant,
            content.Length == 0 ? null : content.ToString(),
            finalCalls.Count == 0 ? null : finalCalls,
            FinishReason: finishReason,
            InputTokens: promptTokens,
            OutputTokens: completionTokens);
    }

    private static JsonElement ParseArguments(StringBuilder builder)
    {
        var raw = builder.ToString().Trim();
        if (raw.Length == 0) return JsonDocument.Parse("{}").RootElement.Clone();
        try
        {
            return JsonDocument.Parse(raw).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }
}

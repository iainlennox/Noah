using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;
using Noah.LLM;

namespace Noah.LLM.Providers;

/// <summary>
/// Anthropic Messages API streaming client (with tool use and tool_result blocks).
/// </summary>
public sealed class AnthropicClient : ILLMClient
{
    private readonly HttpClient _http;
    private readonly LlmProviderOptions _opts;

    public AnthropicClient(LlmProviderOptions opts, HttpClient? http = null)
    {
        _opts = opts;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public string DisplayName => $"{_opts.Model} (anthropic)";

    public async Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct)
    {
        var url = (_opts.BaseUrl ?? "https://api.anthropic.com").TrimEnd('/') + "/v1/messages";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.TryAddWithoutValidation("x-api-key", _opts.ApiKey);
        httpRequest.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        ProviderHeaders.Apply(httpRequest, _opts);
        httpRequest.Content = new StringContent(BuildPayload(request), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new LlmProviderException(response.StatusCode, Noah.LLM.Text.Truncate(error, 800));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await ReadStreamAsync(request, onDelta, reader, ct).ConfigureAwait(false);
    }

    private string BuildPayload(ChatRequest request)
    {
        var (system, messages) = AnthropicMapper.Map(request.Messages);

        var json = new JsonObject
        {
            ["model"] = _opts.Model,
            ["max_tokens"] = request.Options.MaxTokens,
            ["stream"] = true,
        };
        if (_opts.Temperature is { } temperature) json["temperature"] = temperature;
        if (system is not null) json["system"] = MarkSystemCacheable(system);
        json["messages"] = messages;

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description ?? "",
                    ["input_schema"] = tool.Parameters is not null
                        ? JsonNode.Parse(tool.Parameters.RootElement.GetRawText())
                        : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                });
            }
            // Mark the tool block cacheable: the breakpoint on the final tool
            // caches every preceding tool definition too.
            if (tools.Count > 0)
                (tools[^1] as JsonObject)!["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            json["tools"] = tools;
        }

        return json.ToJsonString(NoahJson.Options);
    }

    private static JsonArray MarkSystemCacheable(JsonArray system)
    {
        // Anthropic caches the whole system start at the last breakpoint, so one
        // on the final system block covers all of them.
        var index = system.Count - 1;
        if (index >= 0 && system[index] is JsonObject block)
            block["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        return system;
    }

    private static async Task<ChatMessage> ReadStreamAsync(ChatRequest request, Action<AssistantDelta>? onDelta, StreamReader reader, CancellationToken ct)
    {
        var content = new StringBuilder();
        var toolBlocks = new Dictionary<int, (string id, string name, StringBuilder args)>();
        string? finishReason = null;
        int? inputTokens = null;
        int? outputTokens = null;
        int? cachedTokens = null;
        var finished = false;

        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            request.OnRawChunk?.Invoke(line);
            var data = line[5..].Trim();
            if (data.Length == 0) continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var typeElement))
            {
                switch (typeElement.GetString())
                {
                    case "error":
                        throw root.TryGetProperty("error", out var er)
                            ? StreamError.From(er)
                            : new InvalidOperationException("Provider error.");

                    case "message_start":
                        if (root.TryGetProperty("message", out var started)
                            && started.ValueKind == JsonValueKind.Object
                            && started.TryGetProperty("usage", out var startUsage)
                            && startUsage.ValueKind == JsonValueKind.Object)
                        {
                            if (startUsage.TryGetProperty("input_tokens", out var inTok)
                                && inTok.ValueKind == JsonValueKind.Number)
                                inputTokens = inTok.GetInt32();
                            if (startUsage.TryGetProperty("cache_read_input_tokens", out var cacheRead)
                                && cacheRead.ValueKind == JsonValueKind.Number)
                                cachedTokens = cacheRead.GetInt32();
                        }
                        break;

                    case "message_delta":
                        if (root.TryGetProperty("delta", out var turnDelta)
                            && turnDelta.ValueKind == JsonValueKind.Object
                            && turnDelta.TryGetProperty("stop_reason", out var stopReason)
                            && stopReason.ValueKind == JsonValueKind.String
                            && stopReason.GetString() is { Length: > 0 } reason)
                            finishReason = reason;
                        if (root.TryGetProperty("usage", out var turnUsage)
                            && turnUsage.ValueKind == JsonValueKind.Object
                            && turnUsage.TryGetProperty("output_tokens", out var outTok)
                            && outTok.ValueKind == JsonValueKind.Number)
                            outputTokens = outTok.GetInt32();
                        break;

                    // message_stop is the provider's authoritative stop token.
                    // Terminate here rather than waiting for the socket to close,
                    // which some proxies never do once generation has ended.
                    case "message_stop":
                        finished = true;
                        break;

                    case "content_block_start":
                        if (root.TryGetProperty("index", out var blockIndex)
                            && root.TryGetProperty("content_block", out var block)
                            && block.ValueKind == JsonValueKind.Object
                            && block.TryGetProperty("type", out var blockType)
                            && blockType.GetString() == "tool_use")

                        {
                            var id = block.TryGetProperty("id", out var bid) ? bid.GetString() ?? "" : "";
                            var name = block.TryGetProperty("name", out var bn) ? bn.GetString() ?? "" : "";
                            toolBlocks[blockIndex.GetInt32()] = (id, name, new StringBuilder());
                            onDelta?.Invoke(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
                                blockIndex.GetInt32(), id, name)));
                        }
                        break;

                    case "content_block_delta":
                        if (root.TryGetProperty("index", out var deltaIndex)
                            && root.TryGetProperty("delta", out var delta)
                            && delta.ValueKind == JsonValueKind.Object
                            && delta.TryGetProperty("type", out var deltaType))
                        {
                            var index = deltaIndex.GetInt32();
                            if (deltaType.GetString() == "text_delta"
                                && delta.TryGetProperty("text", out var textElement)
                                && textElement.GetString() is { Length: > 0 } text)
                            {
                                content.Append(text);
                                onDelta?.Invoke(new AssistantDelta(ContentDelta: text));
                            }
                            else if (deltaType.GetString() == "thinking_delta"
                                     && delta.TryGetProperty("thinking", out var thinkingText)
                                     && thinkingText.GetString() is { Length: > 0 } thinking)
                            {
                                onDelta?.Invoke(new AssistantDelta(ReasoningDelta: thinking));
                            }
                            else if (deltaType.GetString() == "input_json_delta"
                                     && delta.TryGetProperty("partial_json", out var partial))
                            {
                                if (!toolBlocks.TryGetValue(index, out var entry))
                                {
                                    entry = (string.Empty, string.Empty, new StringBuilder());
                                    toolBlocks[index] = entry;
                                }
                                var argumentsDelta = partial.GetString();
                                entry.args.Append(argumentsDelta);
                                onDelta?.Invoke(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
                                    index,
                                    entry.id,
                                    ArgumentsDelta: argumentsDelta)));
                            }
                        }
                        break;
                }
            }
            if (finished) break;
        }

        var calls = toolBlocks
            .OrderBy(kv => kv.Key)
            .Select(kv => new ToolCallInfo(
                kv.Value.id,
                kv.Value.name,
                ParseArguments(kv.Value.args)))
            .ToList();

        return new ChatMessage(
            MessageRole.Assistant,
            content.Length == 0 ? null : content.ToString(),
            calls.Count == 0 ? null : calls,
            FinishReason: finishReason,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            CachedTokens: cachedTokens);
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

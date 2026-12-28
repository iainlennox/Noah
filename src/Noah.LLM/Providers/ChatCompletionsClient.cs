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
/// Streaming client for any OpenAI-compatible <c>/chat/completions</c> endpoint
/// (OpenAI, Ollama, vLLM, LM Studio, Groq, etc.).
/// </summary>
public class ChatCompletionsClient : ILLMClient
{
    protected readonly HttpClient Http;
    protected readonly LlmProviderOptions Opts;

    public ChatCompletionsClient(LlmProviderOptions opts, HttpClient? http = null)
    {
        Opts = opts;
        Http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public virtual string DisplayName => $"{Opts.Model} (openai-compatible)";

    public virtual async Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct)
    {
        var url = ResolveUrl();
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        PrepareRequest(httpRequest);
        httpRequest.Content = new StringContent(BuildPayload(request), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new LlmProviderException(response.StatusCode, Noah.LLM.Text.Truncate(error, 800));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await ReadStreamAsync(request, onDelta, reader, ct).ConfigureAwait(false);
    }

    protected virtual string ResolveUrl()
    {
        var baseUrl = (Opts.BaseUrl ?? "https://api.openai.com").TrimEnd('/');
        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return baseUrl;
        if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return baseUrl + "/chat/completions";
        return baseUrl + "/v1/chat/completions";
    }

    protected virtual void PrepareRequest(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Opts.ApiKey}");
        ProviderHeaders.Apply(request, Opts);
    }

    private string BuildPayload(ChatRequest request)
    {
        var json = new JsonObject
        {
            ["model"] = Opts.Model,
            ["stream"] = true,
            ["max_tokens"] = request.Options.MaxTokens,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (Opts.Temperature is { } temperature) json["temperature"] = temperature;

        var messages = new JsonArray();
        foreach (var message in request.Messages) messages.Add(ToWireMessage(message));
        json["messages"] = messages;

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools) tools.Add(ToWireTool(tool));
            json["tools"] = tools;
        }

        if (Opts.ExtraBody is not null)
            foreach (var (name, value) in Opts.ExtraBody)
                if (!json.ContainsKey(name)) json[name] = JsonNode.Parse(value.GetRawText());

        return json.ToJsonString(NoahJson.Options);
    }

    internal static JsonObject ToWireMessage(ChatMessage m) => m.Role switch
    {
        MessageRole.System => new JsonObject { ["role"] = "system", ["content"] = m.Content ?? "" },
        MessageRole.User => new JsonObject { ["role"] = "user", ["content"] = m.Content ?? "" },
        MessageRole.Assistant => BuildAssistant(m),
        MessageRole.Tool => new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = m.ToolCallId ?? "",
            ["content"] = m.Content ?? "",
        },
        _ => new JsonObject { ["role"] = "user", ["content"] = m.Content ?? "" },
    };

    private static JsonObject BuildAssistant(ChatMessage m)
    {
        var json = new JsonObject { ["role"] = "assistant", ["content"] = m.Content ?? "" };
        if (m.ToolCalls is { Count: > 0 })
        {
            var calls = new JsonArray();
            foreach (var call in m.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["arguments"] = call.ArgumentsJson,
                    },
                });
            }
            json["tool_calls"] = calls;
        }
        return json;
    }

    internal static JsonObject ToWireTool(ToolSchema tool)
    {
        var function = new JsonObject
        {
            ["name"] = tool.Name,
            ["description"] = tool.Description ?? "",
            ["parameters"] = tool.Parameters is not null
                ? JsonNode.Parse(tool.Parameters.RootElement.GetRawText())
                : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        };
        return new JsonObject { ["type"] = "function", ["function"] = function };
    }

    /// <summary>
    /// How long to wait for token usage once the answer is complete. Some
    /// providers send it in its own chunk; others keep the stream open forever.
    /// </summary>
    private static readonly TimeSpan UsageGracePeriod = TimeSpan.FromSeconds(1);

    private static async Task<ChatMessage> ReadStreamAsync(ChatRequest request, Action<AssistantDelta>? onDelta, StreamReader reader, CancellationToken ct)
    {
        var content = new StringBuilder();
        var toolCalls = new Dictionary<int, (string? id, string name, StringBuilder args)>();
        string? finishReason = null;
        int? promptTokens = null;
        int? completionTokens = null;
        int? cachedTokens = null;
        using var usageWait = CancellationTokenSource.CreateLinkedTokenSource(ct);

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(usageWait.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (finishReason is not null && !ct.IsCancellationRequested
                                       && ex is OperationCanceledException or IOException)
            {
                break; // The answer is complete; only its usage is missing.
            }
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            request.OnRawChunk?.Invoke(line);
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            if (data.Length == 0) continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (finishReason is null && root.TryGetProperty("error", out var error))
                throw StreamError.From(error);

            // Usage arrives on the final chunk when stream_options.include_usage
            // is set (and may be its own chunk with empty choices on some proxies).
            // Providers also emit it as an explicit null, so only touch real objects.
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var promptEl) && promptEl.ValueKind == JsonValueKind.Number)
                    promptTokens = promptEl.GetInt32();
                if (usage.TryGetProperty("completion_tokens", out var completionEl) && completionEl.ValueKind == JsonValueKind.Number)
                    completionTokens = completionEl.GetInt32();
                if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails)
                    && promptDetails.ValueKind == JsonValueKind.Object
                    && promptDetails.TryGetProperty("cached_tokens", out var cachedEl)
                    && cachedEl.ValueKind == JsonValueKind.Number)
                    cachedTokens = cachedEl.GetInt32();
            }

            // Past the finish reason only usage matters; ignore stray deltas.
            if (finishReason is not null)
            {
                if (promptTokens is not null) break;
                continue;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                continue;

            // The finish_reason field is the provider's authoritative stop
            // token. Providers disagree about whether [DONE] follows (and some
            // keep the stream open, re-emitting old chunks), so the answer ends
            // here; reading continues only briefly, for a separate usage chunk.
            // The delta is processed first so a chunk that carries both content
            // and finish_reason still delivers its text.
            if (choices[0].ValueKind != JsonValueKind.Object) continue;

            if (!choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                // The finish chunk (delta:{}) still carries finish_reason; handle
                // it below without requiring a delta object.
            }

            if (delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("content", out var contentElement)
                    && contentElement.ValueKind == JsonValueKind.String
                    && contentElement.GetString() is { Length: > 0 } text)
                {
                    content.Append(text);
                    onDelta?.Invoke(new AssistantDelta(ContentDelta: text));
                }

                // Providers disagree on the reasoning field name: some emit
                // "reasoning", DeepSeek-style gateways emit "reasoning_content".
                if ((delta.TryGetProperty("reasoning", out var reasoningElement)
                     || delta.TryGetProperty("reasoning_content", out reasoningElement))
                    && reasoningElement.ValueKind == JsonValueKind.String
                    && reasoningElement.GetString() is { Length: > 0 } reason)
                {
                    onDelta?.Invoke(new AssistantDelta(ReasoningDelta: reason));
                }

                if (delta.TryGetProperty("tool_calls", out var calls))
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object) continue;
                    var index = call.TryGetProperty("index", out var indexElement)
                        ? indexElement.GetInt32()
                        : toolCalls.Count;
                    if (!toolCalls.TryGetValue(index, out var entry))
                    {
                        entry = (null, string.Empty, new StringBuilder());
                        toolCalls[index] = entry;
                    }
                    if (call.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                        entry.id = idElement.GetString();
                    if (!call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                    {
                        // A tool-call delta with no function is a phantom; drop it
                        // so the agent loop does not re-open the turn on it.
                        toolCalls.Remove(index);
                        continue;
                    }
                    string? nameDelta = null;
                    if (function.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
                    {
                        nameDelta = nameElement.GetString() ?? string.Empty;
                        entry.name += nameDelta;
                    }
                    string? argumentsDelta = null;
                    if (function.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind == JsonValueKind.String)
                    {
                        argumentsDelta = argsElement.GetString();
                        entry.args.Append(argumentsDelta);
                    }
                    // Tuples are value types: write the mutated local back so
                    // id/name survive (args is a shared StringBuilder).
                    toolCalls[index] = entry;
                    if (!string.IsNullOrEmpty(nameDelta) || !string.IsNullOrEmpty(argumentsDelta))
                        onDelta?.Invoke(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
                            index,
                            entry.id,
                            nameDelta,
                            argumentsDelta)));
                }
            }
            }

            if (choices[0].TryGetProperty("finish_reason", out var finish)
                && finish.ValueKind == JsonValueKind.String
                && finish.GetString() is { Length: > 0 } finishText)
                finishReason = finishText;
            if (finishReason is null) continue;
            if (promptTokens is not null) break;
            usageWait.CancelAfter(UsageGracePeriod);
        }

        var finalCalls = toolCalls
            .OrderBy(kv => kv.Key)
            .Select(kv => new ToolCallInfo(
                kv.Value.id ?? Guid.NewGuid().ToString("N"),
                kv.Value.name,
                ParseArguments(kv.Value.args)))
            .ToList();

        return new ChatMessage(
            MessageRole.Assistant,
            content.Length == 0 ? null : content.ToString(),
            finalCalls.Count == 0 ? null : finalCalls,
            FinishReason: finishReason,
            InputTokens: promptTokens,
            OutputTokens: completionTokens,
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
            var fallback = JsonObject.Create(JsonSerializer.SerializeToElement(new { raw }));
            return fallback!.ToJsonString(NoahJson.Options) is string s
                ? JsonDocument.Parse(s).RootElement.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
        }
    }
}

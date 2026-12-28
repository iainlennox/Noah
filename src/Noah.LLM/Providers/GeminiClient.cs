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
/// Google Gemini Generative Language API streaming client. Uses the native
/// <c>models/{model}:streamGenerateContent?alt=sse</c> endpoint with function
/// calling, so tool schemas and results are translated without leaking Gemini's
/// wire shape into the core.
/// </summary>
public sealed class GeminiClient : ILLMClient
{
    private const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";

    private readonly HttpClient _http;
    private readonly LlmProviderOptions _opts;

    public GeminiClient(LlmProviderOptions opts, HttpClient? http = null)
    {
        _opts = opts;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public string DisplayName => $"{_opts.Model} (gemini)";

    public async Task<ChatMessage> CompleteAsync(ChatRequest request, Action<AssistantDelta>? onDelta, CancellationToken ct)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, ResolveUrl());
        if (!string.IsNullOrEmpty(_opts.ApiKey))
            httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", _opts.ApiKey);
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

    private string ResolveUrl()
    {
        var baseUrl = (_opts.BaseUrl ?? DefaultBaseUrl).TrimEnd('/');
        if (baseUrl.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)) return baseUrl;

        var versioned = baseUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
            || baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/v1beta";
        return $"{versioned}/models/{_opts.Model}:streamGenerateContent?alt=sse";
    }

    private string BuildPayload(ChatRequest request)
    {
        var (systemInstruction, contents) = GeminiMapper.Map(request.Messages);

        var json = new JsonObject { ["contents"] = contents };
        if (systemInstruction is not null) json["systemInstruction"] = systemInstruction;

        var generationConfig = new JsonObject { ["maxOutputTokens"] = request.Options.MaxTokens };
        if (_opts.Temperature is { } temperature) generationConfig["temperature"] = temperature;
        json["generationConfig"] = generationConfig;

        if (request.Tools.Count > 0)
        {
            json["tools"] = new JsonArray
            {
                new JsonObject { ["functionDeclarations"] = GeminiMapper.ToFunctionDeclarations(request.Tools) },
            };
        }

        return json.ToJsonString(NoahJson.Options);
    }

    private static async Task<ChatMessage> ReadStreamAsync(ChatRequest request, Action<AssistantDelta>? onDelta, StreamReader reader, CancellationToken ct)
    {
        var content = new StringBuilder();
        var toolCalls = new List<ToolCallInfo>();
        var seenCalls = new HashSet<string>(StringComparer.Ordinal);
        string? finishReason = null;
        int? promptTokens = null;
        int? outputTokens = null;
        int? cachedTokens = null;
        var finished = false;

        while (!finished)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            request.OnRawChunk?.Invoke(line);
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw StreamError.From(error);

            ReadUsage(root, ref promptTokens, ref outputTokens, ref cachedTokens);

            if (!root.TryGetProperty("candidates", out var candidates)
                || candidates.ValueKind != JsonValueKind.Array
                || candidates.GetArrayLength() == 0
                || candidates[0].ValueKind != JsonValueKind.Object)
                continue;

            var candidate = candidates[0];
            if (candidate.TryGetProperty("content", out var candidateContent)
                && candidateContent.ValueKind == JsonValueKind.Object
                && candidateContent.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;

                    if (part.TryGetProperty("text", out var textElement)
                        && textElement.ValueKind == JsonValueKind.String
                        && textElement.GetString() is { Length: > 0 } text)
                    {
                        // Gemini 2.5 streams internal reasoning as thought parts.
                        if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)
                        {
                            onDelta?.Invoke(new AssistantDelta(ReasoningDelta: text));
                        }
                        else
                        {
                            content.Append(text);
                            onDelta?.Invoke(new AssistantDelta(ContentDelta: text));
                        }
                    }

                    if (part.TryGetProperty("functionCall", out var functionCall)
                        && functionCall.ValueKind == JsonValueKind.Object
                        && functionCall.TryGetProperty("name", out var nameElement)
                        && nameElement.GetString() is { Length: > 0 } name)
                    {
                        var args = functionCall.TryGetProperty("args", out var argsElement)
                            ? argsElement.GetRawText()
                            : "{}";
                        // Function calls arrive whole and may be replayed across
                        // chunks; dedupe so the turn does not execute twice.
                        if (!seenCalls.Add(name + "\u0000" + args)) continue;

                        var id = Guid.NewGuid().ToString("N");
                        toolCalls.Add(new ToolCallInfo(id, name, ParseArguments(args)));
                        onDelta?.Invoke(new AssistantDelta(ToolCallDelta: new ToolCallDeltaInfo(
                            toolCalls.Count - 1, id, name, args)));
                    }
                }
            }

            // finishReason is the authoritative stop token; terminate there
            // rather than waiting for the socket to close.
            if (candidate.TryGetProperty("finishReason", out var finish)
                && finish.ValueKind == JsonValueKind.String
                && finish.GetString() is { Length: > 0 } reason)
            {
                finishReason = NormalizeFinishReason(reason);
                finished = true;
            }
        }

        return new ChatMessage(
            MessageRole.Assistant,
            content.Length == 0 ? null : content.ToString(),
            toolCalls.Count == 0 ? null : toolCalls,
            FinishReason: finishReason,
            InputTokens: promptTokens,
            OutputTokens: outputTokens,
            CachedTokens: cachedTokens);
    }

    private static void ReadUsage(JsonElement root, ref int? promptTokens, ref int? outputTokens, ref int? cachedTokens)
    {
        if (!root.TryGetProperty("usageMetadata", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
        if (TryGetInt(usage, "promptTokenCount", out var prompt)) promptTokens = prompt;
        if (TryGetInt(usage, "candidatesTokenCount", out var candidates)) outputTokens = candidates;
        if (TryGetInt(usage, "cachedContentTokenCount", out var cached)) cachedTokens = cached;
    }

    private static bool TryGetInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    private static string NormalizeFinishReason(string reason) => reason switch
    {
        "MAX_TOKENS" => "length",
        "STOP" => "stop",
        _ => reason.ToLowerInvariant(),
    };

    private static JsonElement ParseArguments(string raw)
    {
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

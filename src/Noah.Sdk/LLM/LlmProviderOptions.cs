using System.Text.Json;

namespace Noah.Sdk.LLM;

public enum LlmProviderKind { OpenAICompatible, AzureOpenAI, Anthropic, Ollama, Gemini }

/// <summary>
/// Provider configuration. Consumed by the provider factories in Noah.LLM.
/// </summary>
public sealed record LlmProviderOptions
{
    public LlmProviderKind Kind { get; init; } = LlmProviderKind.OpenAICompatible;

    public string Model { get; init; } = "";

    public string? BaseUrl { get; init; }

    public string? ApiKey { get; init; }

    /// <summary>Azure model deployments number (e.g. <c>gpt-4o</c>).</summary>
    public string? AzureDeployment { get; init; }

    public string? AzureApiVersion { get; init; } = "2025-01-01-preview";

    public int MaxTokens { get; init; } = 4096;

    /// <summary>
    /// Largest per-request output allowance the agent may use when retrying an
    /// empty response that stopped at <see cref="MaxTokens"/>. The normal
    /// allowance remains unchanged for later requests.
    /// </summary>
    public int MaxAutoOutputTokens { get; init; } = 32768;

    /// <summary>
    /// Hard token limit of the model's context (prompt plus output), or null when
    /// unknown. Unlike the compaction threshold, workflows can never raise it.
    /// </summary>
    public long? ContextLimit { get; init; }

    /// <summary>Maximum automatic retries for an empty output-limit response.</summary>
    public int MaxOutputRetries { get; init; } = 2;

    public double? Temperature { get; init; }

    public TimeSpan? Timeout { get; init; }

    /// <summary>Optional override for the default system prompt baseline.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>
    /// Extra HTTP headers sent on every provider request. Used by gateways that
    /// require routing/session headers (e.g. OpenCode Go's <c>x-opencode-session</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// Extra fields for the body of every OpenAI-compatible request, for options that only
    /// some servers have (e.g. <c>reasoning_effort</c>). Fields Noah sets itself are not replaced.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement>? ExtraBody { get; init; }
}

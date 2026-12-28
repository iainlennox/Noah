namespace Noah.Sdk.Models;

/// <summary>
/// Provider-reported token usage for a single model response. <see cref="CachedTokens"/>
/// is the portion of the prompt served from the provider's prompt cache (0 when
/// the provider does not report caching).
/// </summary>
public sealed record TokenUsage(int InputTokens, int OutputTokens, int CachedTokens);

/// <summary>
/// How much of the model's context is occupied. Estimated while a request is in
/// flight, then replaced by the provider's own count when it reports one.
/// </summary>
public sealed record ContextUsage(long Tokens, bool Estimated);

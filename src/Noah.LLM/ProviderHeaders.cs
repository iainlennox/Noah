using Noah.Sdk.LLM;

namespace Noah.LLM;

/// <summary>
/// Applies the user-agent and any configured extra headers to an outgoing
/// provider request. Gateways such as OpenCode Go require a client-identifying
/// user-agent and a stable session header to route requests efficiently.
/// </summary>
internal static class ProviderHeaders
{
    public const string UserAgent = "noah/0.1.0";

    public static void Apply(HttpRequestMessage request, LlmProviderOptions options)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (options.Headers is null) return;

        foreach (var (name, value) in options.Headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }
}

using Noah.LLM.Providers;
using Noah.Sdk.LLM;

namespace Noah.LLM;

public static class LlmClientFactory
{
    /// <summary>Builds the provider client for the given options.</summary>
    public static ILLMClient Create(LlmProviderOptions opts, HttpClient? http = null)
    {
        var client = http;
        if (opts.Timeout is { } timeout)
        {
            client ??= new HttpClient();
            client.Timeout = timeout;
        }
        client ??= new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        return opts.Kind switch
        {
            LlmProviderKind.AzureOpenAI => new AzureChatCompletionsClient(opts, client),
            LlmProviderKind.Anthropic => new AnthropicClient(opts, client),
            LlmProviderKind.Gemini => new GeminiClient(opts, client),
            LlmProviderKind.Ollama => new OllamaClient(opts, client),
            _ => new ChatCompletionsClient(opts, client),
        };
    }
}
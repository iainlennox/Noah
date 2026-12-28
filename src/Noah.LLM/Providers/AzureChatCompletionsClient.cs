using System.Net.Http.Headers;
using Noah.Sdk.LLM;

namespace Noah.LLM.Providers;

/// <summary>
/// Azure OpenAI hosting of the chat-completions wire format: api-key header and
/// <c>/openai/deployments/&lt;deployment&gt;/chat/completions</c> URL shape.
/// </summary>
public sealed class AzureChatCompletionsClient : ChatCompletionsClient
{
    public AzureChatCompletionsClient(LlmProviderOptions opts, HttpClient? http = null)
        : base(opts, http)
    {
    }

    public override string DisplayName => $"{Opts.Model} (azure)";

    protected override string ResolveUrl()
    {
        var baseUrl = (Opts.BaseUrl
            ?? throw new InvalidOperationException("Azure OpenAI requires a BaseUrl (https://<resource>.openai.azure.com)."))
            .TrimEnd('/');
        var deployment = Opts.AzureDeployment ?? Opts.Model;
        var version = Opts.AzureApiVersion ?? "2025-01-01-preview";
        return $"{baseUrl}/openai/deployments/{deployment}/chat/completions?api-version={version}";
    }

    protected override void PrepareRequest(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("api-key", Opts.ApiKey);
        ProviderHeaders.Apply(request, Opts);
    }
}
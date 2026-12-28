using System.Net;

namespace Noah.Sdk.LLM;

/// <summary>An HTTP error returned by an LLM provider.</summary>
public sealed class LlmProviderException : InvalidOperationException
{
    public LlmProviderException(HttpStatusCode statusCode, string responseBody)
        : base($"Provider error {(int)statusCode}: {responseBody}")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

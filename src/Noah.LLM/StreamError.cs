using System.Net;
using System.Text.Json;
using Noah.Sdk.LLM;

namespace Noah.LLM;

/// <summary>
/// Turns an error sent partway through a reply into the exception the same error would
/// have been as an HTTP status, so that callers can tell one worth retrying from one
/// that will only fail again.
/// </summary>
internal static class StreamError
{
    public static Exception From(JsonElement error)
    {
        var body = Text.Truncate(error.GetRawText(), 800);
        return Status(error) is { } status
            ? new LlmProviderException(status, body)
            : new InvalidOperationException($"Provider error: {body}");
    }

    private static HttpStatusCode? Status(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return null;
        if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out var number) && number is >= 400 and <= 599)
            return (HttpStatusCode)number;

        return error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() switch
            {
                "server_error" or "api_error" => HttpStatusCode.InternalServerError,
                "overloaded_error" => HttpStatusCode.ServiceUnavailable,
                "rate_limit_error" => HttpStatusCode.TooManyRequests,
                _ => null,
            }
            : null;
    }
}

using System.Net;
using Noah.Sdk.LLM;

namespace Noah.Core.Engine;

/// <summary>
/// Repeats a model request that failed for a reason likely to pass: a dropped
/// connection, a timeout, or a busy or restarting server.
/// </summary>
internal static class TransientRetry
{
    // Long enough together for a local model that crashed to be restarted and loaded again.
    public static readonly IReadOnlyList<TimeSpan> DefaultDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    public static async Task<T> RunAsync<T>(
        Func<Task<T>> send,
        IReadOnlyList<TimeSpan> delays,
        Action<string, TimeSpan>? onRetry,
        CancellationToken ct)
    {
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            string problem;
            try
            {
                return await send().ConfigureAwait(false);
            }
            // HttpClient reports its own timeout as a cancellation.
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                problem = "The model did not respond within the time limit.";
                // Each timeout can already have taken minutes, so repeat it only once.
                if (attempt >= delays.Count || ++timeouts > 1) throw new TimeoutException(problem, ex);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < delays.Count && IsTransient(ex))
            {
                problem = ex.Message;
            }

            onRetry?.Invoke(problem, delays[attempt]);
            await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
        }
    }

    public static bool IsTransient(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static bool IsTransient(Exception ex) => ex switch
    {
        LlmProviderException provider => IsTransient(provider.StatusCode),
        HttpRequestException or IOException => true,
        _ => false,
    };
}

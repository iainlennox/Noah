namespace Noah.Sdk.Models;

/// <summary>Tokens a model read and wrote over several replies, and how fast.</summary>
public sealed record ModelSpeed(long Read, long Written, double? ReadPerSecond, double? WrittenPerSecond)
{
    // Shorter times say more about buffering than about the model.
    private const int MinMilliseconds = 500;

    /// <summary>Adds up the replies whose provider reported usage, or null when none did.</summary>
    public static ModelSpeed? Of(IEnumerable<ChatMessage> messages)
    {
        long read = 0, written = 0, timedRead = 0, timedWritten = 0, readMs = 0, writeMs = 0;
        foreach (var message in messages)
        {
            if (message.Role != MessageRole.Assistant || message.OutputTokens is not { } output) continue;
            var input = message.InputTokens ?? 0;
            var cached = message.CachedTokens ?? 0;
            // Some providers leave cached tokens out of the input count.
            var fresh = input >= cached ? input - cached : input;
            read += fresh;
            written += output;
            if (message.ReadMs is { } waited) (timedRead, readMs) = (timedRead + fresh, readMs + waited);
            if (message.WriteMs is { } wrote) (timedWritten, writeMs) = (timedWritten + output, writeMs + wrote);
        }
        return written == 0 ? null : new ModelSpeed(read, written, Rate(timedRead, readMs), Rate(timedWritten, writeMs));
    }

    private static double? Rate(long tokens, long milliseconds)
        => milliseconds < MinMilliseconds ? null : tokens * 1000.0 / milliseconds;
}

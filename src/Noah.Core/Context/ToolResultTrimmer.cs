namespace Noah.Core.Context;

/// <summary>
/// Shortens tool results too large for the model's context. Compaction cannot
/// help there: the newest result has to be sent whole or not at all.
/// </summary>
public static class ToolResultTrimmer
{
    /// <summary>
    /// Keeps the start and, mostly, the end of the text, where commands report
    /// their errors and summary. Returns the text unchanged when it fits.
    /// </summary>
    public static string Trim(string text, long maxTokens)
    {
        var tokens = TokenEstimator.Estimate(text);
        if (tokens <= maxTokens) return text;

        // Token density varies along the text, so shrink until the result fits.
        for (var keep = (int)(text.Length * (double)maxTokens / tokens); keep > 0; keep = keep * 4 / 5)
        {
            var head = keep / 3;
            var tail = text.Length - (keep - head);
            if (head > 0 && char.IsHighSurrogate(text[head - 1])) head--;
            if (char.IsLowSurrogate(text[tail])) tail++;
            var trimmed = text[..head] +
                $"\n[... {tail - head} characters omitted: too long for this model's context. " +
                "Narrow the command or read a smaller part to see them ...]\n" +
                text[tail..];
            if (TokenEstimator.Estimate(trimmed) <= maxTokens) return trimmed;
        }
        return "[Result omitted: too long for this model's context.]";
    }
}

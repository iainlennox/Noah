using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Context;

/// <summary>
/// Rough token estimator with per-message overhead. Prose averages four
/// characters per token, but digits, punctuation and non-Latin text are far
/// denser, so they are weighted separately. Good enough for triggering
/// compaction before the provider enforces a hard limit.
/// </summary>
public static class TokenEstimator
{
    public static long Estimate(IReadOnlyList<ChatMessage> messages)
    {
        long total = 0;
        foreach (var m in messages)
        {
            if (!string.IsNullOrEmpty(m.Content)) total += Estimate(m.Content) + 2;
            if (m.ToolCalls is not null)
                foreach (var t in m.ToolCalls)
                    total += 4 + Estimate(t.Name) + Estimate(t.ArgumentsJson);
            total += 4; // role + structural overhead
        }
        return total;
    }

    public static long Estimate(IReadOnlyList<ToolSchema> tools)
        => tools.Sum(t => 8 + Estimate(t.Name) + Estimate(t.Description)
            + Estimate(t.Parameters?.RootElement.GetRawText()));

    public static long Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        long quarters = 0;
        foreach (var c in text)
        {
            quarters += c switch
            {
                >= '0' and <= '9' => 4,
                > '\u007f' => 4,
                _ when char.IsAsciiLetter(c) || char.IsWhiteSpace(c) => 1,
                _ => 2,
            };
        }
        return quarters / 4;
    }
}
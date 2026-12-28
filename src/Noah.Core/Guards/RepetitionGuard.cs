using System.Text;

namespace Noah.Core.Guards;

/// <summary>
/// Runaway-generation guard for the agent loop. Streaming content deltas feed
/// into <see cref="Check"/>; the guard flags when the same substantial sentence
/// is produced over and over, which is the signature of a model stuck in a
/// repetitive loop (e.g. re-predicting its opening line after a tool call).
/// The caller aborts the turn when a repetition is signalled so the provider
/// does not get to burn thousands of tokens on the same content.
/// </summary>
public sealed class RepetitionGuard
{
    private const int MinBlock = 41;
    private const int MaxBlock = 512;

    private readonly int _repeats;
    private readonly StringBuilder _text = new();
    private int? _period;
    private int _runCount;

    public RepetitionGuard(int repeats)
    {
        _repeats = repeats;
    }

    /// <summary>
    /// Appends a content delta and returns the repeated block once it has been
    /// produced <see cref="_repeats"/>+1 consecutive times, otherwise
    /// <see langword="null"/>. Finds the smallest tail period (the repeated
    /// unit) and counts how many consecutive occurrences back it extends, so
    /// the block width adapts to the sentence instead of being fixed.
    /// </summary>
    public string? Check(string delta)
    {
        _text.Append(delta);
        var length = _text.Length;
        var maxPeriod = Math.Min(length / 2, MaxBlock);

        int? period = null;
        for (var p = MinBlock; p <= maxPeriod; p++)
        {
            var matches = true;
            for (var i = 0; i < p; i++)
            {
                if (_text[length - p + i] != _text[length - p * 2 + i])
                {
                    matches = false;
                    break;
                }
            }
            if (matches)
            {
                period = p;
                break;
            }
        }

        if (period is null)
        {
            // Generation diverged: whatever repeat had been building is over.
            _period = null;
            _runCount = 0;
            return null;
        }

        _runCount = _period == period ? _runCount + 1 : 1;
        _period = period;
        return _runCount >= _repeats
            ? _text.ToString(length - period.Value, period.Value)
            : null;
    }
}
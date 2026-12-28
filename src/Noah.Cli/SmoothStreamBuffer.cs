using System.Text;

namespace Noah.Cli;

/// <summary>
/// Adaptive smoothing buffer for LLM token streaming. Decouples bursty network
/// token arrivals from terminal rendering, pacing character delivery into an
/// even, natural flow while dynamically accelerating on large bursts so reading
/// is never throttled.
/// </summary>
internal sealed class SmoothStreamBuffer
{
    private readonly StringBuilder _buffer = new();
    private readonly object _lock = new();

    public bool HasPending
    {
        get
        {
            lock (_lock) return _buffer.Length > 0;
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_lock) return _buffer.Length;
        }
    }

    public void Enqueue(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_lock)
        {
            _buffer.Append(text);
        }
    }

    /// <summary>
    /// Dequeues an adaptive chunk of characters based on current buffer depth.
    /// Small buffer depth paces 1-2 chars per tick; deep buffers scale up to eliminate latency.
    /// </summary>
    public string DequeueAdaptive()
    {
        lock (_lock)
        {
            if (_buffer.Length == 0) return string.Empty;

            int count;
            if (_buffer.Length <= 4) count = 1;
            else if (_buffer.Length <= 12) count = 2;
            else if (_buffer.Length <= 24) count = 3;
            else if (_buffer.Length <= 48) count = 4;
            else count = Math.Clamp(_buffer.Length / 8, 4, 32);

            if (count > _buffer.Length) count = _buffer.Length;

            var result = _buffer.ToString(0, count);
            _buffer.Remove(0, count);
            return result;
        }
    }

    /// <summary>
    /// Immediately drains and returns all remaining buffered text.
    /// </summary>
    public string Flush()
    {
        lock (_lock)
        {
            if (_buffer.Length == 0) return string.Empty;
            var result = _buffer.ToString();
            _buffer.Clear();
            return result;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _buffer.Clear();
        }
    }
}

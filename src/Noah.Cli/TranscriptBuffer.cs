namespace Noah.Cli;

/// <summary>Bounded transcript storage with an offset-from-live viewport.</summary>
internal sealed class TranscriptBuffer
{
    private readonly int _capacity;
    private readonly List<string> _lines = new();
    private IReadOnlyList<string> _tail = Array.Empty<string>();
    private int _offset;
    private int _unseen;

    public TranscriptBuffer(int capacity = 50_000)
    {
        _capacity = Math.Max(1, capacity);
    }

    public bool IsLive => _offset == 0;
    public int Offset => _offset;
    public int Unseen => _unseen;
    public int Count => _lines.Count + _tail.Count;

    public void Append(IEnumerable<string> lines)
    {
        var added = lines.ToList();
        if (added.Count == 0) return;
        _lines.AddRange(added);
        if (_offset > 0)
        {
            _offset += added.Count;
            _unseen += added.Count;
        }
        Trim();
    }

    public void SetTail(IReadOnlyList<string> lines)
    {
        if (_offset > 0) _offset = Math.Max(0, _offset + lines.Count - _tail.Count);
        _tail = lines;
    }

    public void ClearTail()
    {
        if (_offset > 0) _offset = Math.Max(0, _offset - _tail.Count);
        _tail = Array.Empty<string>();
    }

    public void CommitTail(IEnumerable<string> lines)
    {
        var committed = lines.ToList();
        if (_offset > 0)
        {
            _offset = Math.Max(0, _offset + committed.Count - _tail.Count);
            _unseen += committed.Count;
        }
        _tail = Array.Empty<string>();
        _lines.AddRange(committed);
        Trim();
    }

    public void Clear()
    {
        _lines.Clear();
        _tail = Array.Empty<string>();
        _offset = 0;
        _unseen = 0;
    }

    public void PageUp(int viewportHeight) => ScrollBy(Math.Max(1, viewportHeight - 2), viewportHeight);

    public void PageDown(int viewportHeight) => ScrollBy(-Math.Max(1, viewportHeight - 2), viewportHeight);

    public void GoToTop(int viewportHeight)
    {
        _offset = MaxOffset(viewportHeight);
    }

    public void GoLive()
    {
        _offset = 0;
        _unseen = 0;
    }

    public IReadOnlyList<string> Visible(int viewportHeight)
    {
        viewportHeight = Math.Max(0, viewportHeight);
        if (viewportHeight == 0 || Count == 0) return Array.Empty<string>();
        _offset = Math.Min(_offset, MaxOffset(viewportHeight));

        var all = _tail.Count == 0 ? _lines : _lines.Concat(_tail).ToList();
        var end = Math.Max(0, all.Count - _offset);
        var start = Math.Max(0, end - viewportHeight);
        return all.Skip(start).Take(end - start).ToList();
    }

    private void ScrollBy(int delta, int viewportHeight)
    {
        _offset = Math.Clamp(_offset + delta, 0, MaxOffset(viewportHeight));
        if (_offset == 0) _unseen = 0;
    }

    private int MaxOffset(int viewportHeight) => Math.Max(0, Count - Math.Max(1, viewportHeight));

    private void Trim()
    {
        var remove = Math.Max(0, _lines.Count - _capacity);
        if (remove == 0) return;
        _lines.RemoveRange(0, remove);
        // Offset is measured from the live end. Removing oldest rows does not
        // change the distance from that end unless the viewport itself falls
        // beyond retained history; Visible clamps that case for its height.
    }
}

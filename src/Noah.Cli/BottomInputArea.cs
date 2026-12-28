using System.Text;

namespace Noah.Cli;

/// <summary>
/// A full-screen terminal surface with a fixed header, application-managed
/// transcript viewport and persistent composer. The composer is a divider,
/// three or more editable input rows (it
/// grows upward as the buffer wraps or gains newlines) and a hint/status row.
/// The hardware cursor is hidden and a caret is drawn into the input, so output
/// rendering and typing never fight over the same position.
/// </summary>
internal sealed class BottomInputArea
{
    private const int MinHeight = 10;
    internal const int DefaultInputRows = 3;
    private const int DefaultReservedRows = 1 + DefaultInputRows + 1;
    private const int MinTaskPaneWidth = 28;
    private const int PreferredTaskPaneWidth = 36;
    private const int MinTranscriptWidthWithPane = 56;
    private const int MaxSuggestions = 8;
    internal const string DefaultPlaceholder = "Ask a question or describe a change\u2026";
    internal const string FooterCredit = "Iain Rae Lennox";

    private static readonly char[] Whitespace = { ' ', '\t', '\n', '\r' };

    private static readonly string SaveCursor = "\u001b7";
    private static readonly string RestoreCursor = "\u001b8";
    private static readonly string HideCursor = "\u001b[?25l";
    private static readonly string ShowCursor = "\u001b[?25h";
    private static readonly string ResetScrollRegion = "\u001b[r";
    private static readonly string EnterAlternateScreen = "\u001b[?1049h";
    private static readonly string ExitAlternateScreen = "\u001b[?1049l";
    private static readonly string BeginSynchronizedUpdate = "\u001b[?2026h";
    private static readonly string EndSynchronizedUpdate = "\u001b[?2026l";
    private static readonly string Inverse = "\u001b[7m";
    private static readonly string Reset = "\u001b[0m";

    private readonly object _io;
    private readonly string _prompt;
    private readonly StringBuilder _buffer = new();
    private readonly TranscriptBuffer _transcript = new();

    private Func<IReadOnlyList<string>> _bannerFactory = static () => Array.Empty<string>();
    private string _placeholder = DefaultPlaceholder;
    private IReadOnlyList<string> _banner = Array.Empty<string>();
    private int _cursor;
    private string _hintLeft = string.Empty;
    private string _hintRight = string.Empty;
    private bool _enabled;
    private bool _alternateScreen;
    private int _drawnWidth;
    private int _regionHeight;
    private int _regionTop;
    private int _regionBottom;
    private int _reservedRows;
    private string[] _paintedRows = Array.Empty<string>();
    private IReadOnlyList<SlashCommand> _suggestions = Array.Empty<SlashCommand>();
    private IReadOnlyList<TaskPaneItem> _tasks = Array.Empty<TaskPaneItem>();
    private int _selected;
    private string? _completionPrefix;

    public BottomInputArea(object consoleLock, string prompt = "\u203a ")
    {
        _io = consoleLock;
        _prompt = prompt;
    }

    public bool Enabled => _enabled;

    /// <summary>True while the slash-command completion menu is showing.</summary>
    public bool CompletionOpen => _suggestions.Count > 0;

    public string Text => _buffer.ToString();

    internal string PlaceholderText => _placeholder;

    /// <summary>Changes the guidance shown while the composer is empty.</summary>
    public void SetPlaceholder(string? placeholder)
    {
        _placeholder = string.IsNullOrWhiteSpace(placeholder) ? DefaultPlaceholder : placeholder;
        Draw();
    }

    /// <summary>The width available to conversation content at the current terminal size.</summary>
    public int TranscriptWidth
    {
        get
        {
            var width = Width();
            return TaskPaneWidth(width) is var paneWidth and > 0
                ? Math.Max(1, width - paneWidth - 2)
                : Math.Max(1, width - 1);
        }
    }

    /// <summary>Replaces the persistent task pane without adding another checklist to the transcript.</summary>
    public void SetTasks(IReadOnlyList<TaskPaneItem> tasks)
    {
        lock (_io)
        {
            _tasks = tasks.ToArray();
            Draw();
        }
    }

    /// <summary>
    /// Enters a full-screen surface and paints the fixed header, transcript and composer.
    /// </summary>
    public bool TryStart(Func<IReadOnlyList<string>> bannerFactory)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) return false;
        var height = Height();
        if (height < MinHeight) return false;

        _bannerFactory = bannerFactory;
        _banner = bannerFactory();
        _drawnWidth = Width();
        if (!TryComputeRegion(height, _banner.Count, DefaultReservedRows, out _regionTop, out _regionBottom)) return false;
        _regionHeight = height;
        _reservedRows = DefaultReservedRows;

        lock (_io)
        {
            if (!_alternateScreen)
            {
                Console.Write(EnterAlternateScreen);
                _alternateScreen = true;
            }
            Console.Write("\u001b[2J");
            Console.Write("\u001b[1;1H");
            Console.Write(ResetScrollRegion);
            Console.Write(HideCursor);
            Console.Out.Flush();
            _paintedRows = new string[height + 1];
        }

        _enabled = true;
        Draw();
        return true;
    }

    /// <summary>
    /// Repaints the full surface when the terminal is resized.
    /// </summary>
    public void EnsureLayout()
    {
        if (!_enabled) return;
        if (Height() == _regionHeight && Width() == _drawnWidth) return;
        Draw();
    }

    public void SetHint(string left, string right)
    {
        _hintLeft = left;
        _hintRight = right;
        Draw();
    }

    /// <summary>Updates only the persistent hint row for high-frequency activity animation.</summary>
    public void AnimateHint(string left, string right)
    {
        if (!_enabled) return;
        lock (_io)
        {
            _hintLeft = left;
            _hintRight = right;
            if (Width() != _drawnWidth || Height() != _regionHeight)
            {
                Draw();
                return;
            }

            Console.Write(SaveCursor + BeginSynchronizedUpdate);
            PaintRow(_regionHeight, RenderHint(Math.Max(1, Width() - 1)), Width());
            Console.Write(RestoreCursor + EndSynchronizedUpdate);
            Console.Out.Flush();
        }
    }

    public void AppendTranscriptLines(IEnumerable<string> lines)
    {
        lock (_io)
        {
            _transcript.Append(lines);
            Draw();
        }
    }

    public void SetTranscriptTail(IReadOnlyList<string> lines)
    {
        lock (_io)
        {
            _transcript.SetTail(lines);
            Draw();
        }
    }

    public void ClearTranscriptTail()
    {
        lock (_io)
        {
            _transcript.ClearTail();
            Draw();
        }
    }

    public void CommitTranscriptLines(IEnumerable<string> lines)
    {
        lock (_io)
        {
            _transcript.CommitTail(lines);
            Draw();
        }
    }

    public void ClearTranscript()
    {
        lock (_io)
        {
            _transcript.Clear();
            Draw();
        }
    }

    public void PageTranscriptUp()
    {
        lock (_io)
        {
            _transcript.PageUp(Math.Max(1, _regionBottom - _regionTop + 1));
            Draw();
        }
    }

    public void PageTranscriptDown()
    {
        lock (_io)
        {
            _transcript.PageDown(Math.Max(1, _regionBottom - _regionTop + 1));
            Draw();
        }
    }

    public void GoToTranscriptStart()
    {
        lock (_io)
        {
            _transcript.GoToTop(Math.Max(1, _regionBottom - _regionTop + 1));
            Draw();
        }
    }

    public void GoToTranscriptEnd()
    {
        lock (_io)
        {
            _transcript.GoLive();
            Draw();
        }
    }

    /// <summary>
    /// Rebuilds the fixed header (e.g. after the model or permission mode
    /// changes) and repaints it in place.
    /// </summary>
    public void RefreshBanner()
    {
        if (!_enabled) return;
        _drawnWidth = -1;
        Draw();
    }

    /// <summary>
    /// Repaints only the fixed header from the banner factory, without resetting
    /// the scroll region or redrawing the composer. Used by the animation loop
    /// to animate the logo while the agent is working.
    /// </summary>
    public void AnimateBanner()
    {
        if (!_enabled) return;
        lock (_io)
        {
            if (Width() != _drawnWidth || Height() != _regionHeight)
            {
                Draw();
                return;
            }

            _banner = _bannerFactory();
            Console.Write(SaveCursor + BeginSynchronizedUpdate);
            for (var i = 0; i < _banner.Count; i++)
                PaintRow(i + 1, _banner[i], Width());
            Console.Write(RestoreCursor + EndSynchronizedUpdate);
            Console.Out.Flush();
        }
    }

    public void Clear()
    {
        _buffer.Clear();
        _cursor = 0;
        Draw();
    }

    /// <summary>
    /// Applies a key press to the input buffer. Returns <see langword="true"/>
    /// when the key was consumed; <paramref name="submitted"/> is non-null when
    /// Enter committed a line (which has already been cleared from the buffer).
    /// Ctrl+J (or Shift+Enter) inserts a newline for multi-line input.
    /// </summary>
    public bool HandleKey(ConsoleKeyInfo key, out string? submitted)
    {
        submitted = null;
        if (!_enabled) return false;

        // Escape dismisses the completion menu; when it is closed the TUI
        // handles Escape itself (cancel the running request).
        if (key.Key == ConsoleKey.Escape)
        {
            if (_suggestions.Count == 0) return false;
            ClearSuggestions();
            Draw();
            return true;
        }

        // A newline is Ctrl+J / Shift+Enter. Terminals commonly deliver Ctrl+J
        // as Enter with an LF keychar (0x0A) rather than a distinct J key, so
        // both spellings are accepted.
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var newline = (key.Key == ConsoleKey.Enter && key.KeyChar == '\n')
                      || (key.Key == ConsoleKey.Enter && key.Modifiers.HasFlag(ConsoleModifiers.Shift))
                      || (ctrl && key.Key == ConsoleKey.J);
        if (newline)
        {
            _buffer.Insert(_cursor, '\n');
            _cursor++;
            Draw();
            return true;
        }

        switch (key.Key)
        {
            case ConsoleKey.Tab:
                return AcceptCompletion();
            case ConsoleKey.Enter:
                if (_suggestions.Count > 0)
                {
                    // Run the highlighted command directly so arrow-key
                    // selection is honoured. Submitting the raw buffer would
                    // send "/" and always run /help regardless of the pick.
                    var pick = _suggestions[Math.Clamp(_selected, 0, _suggestions.Count - 1)];
                    submitted = "/" + pick.Name;
                }
                else
                {
                    submitted = _buffer.ToString();
                }
                _buffer.Clear();
                _cursor = 0;
                ClearSuggestions();
                Draw();
                return true;
            case ConsoleKey.Backspace:
                if (_cursor > 0)
                {
                    _buffer.Remove(_cursor - 1, 1);
                    _cursor--;
                }
                Draw();
                return true;
            case ConsoleKey.Delete:
                if (_cursor < _buffer.Length) _buffer.Remove(_cursor, 1);
                Draw();
                return true;
            case ConsoleKey.LeftArrow:
                if (_cursor > 0) _cursor--;
                Draw();
                return true;
            case ConsoleKey.RightArrow:
                if (_cursor < _buffer.Length) _cursor++;
                Draw();
                return true;
            case ConsoleKey.UpArrow:
            case ConsoleKey.Home:
                if (key.Key == ConsoleKey.UpArrow && _suggestions.Count > 0)
                {
                    _selected = (_selected - 1 + _suggestions.Count) % _suggestions.Count;
                    Draw();
                    return true;
                }
                if (key.Key == ConsoleKey.Home) { _cursor = 0; }
                else _cursor = MoveVertical(-1);
                Draw();
                return true;
            case ConsoleKey.DownArrow:
            case ConsoleKey.End:
                if (key.Key == ConsoleKey.DownArrow && _suggestions.Count > 0)
                {
                    _selected = (_selected + 1) % _suggestions.Count;
                    Draw();
                    return true;
                }
                if (key.Key == ConsoleKey.End) { _cursor = _buffer.Length; }
                else _cursor = MoveVertical(1);
                Draw();
                return true;
        }

        if (char.IsControl(key.KeyChar)) return false;

        _buffer.Insert(_cursor, key.KeyChar);
        _cursor++;
        Draw();
        return true;
    }

    /// <summary>
    /// Completes the command token to the highlighted suggestion (or the first
    /// match) and leaves the caret after a trailing space so arguments can be
    /// typed. Returns false when no menu is showing.
    /// </summary>
    private bool AcceptCompletion()
    {
        if (_suggestions.Count == 0) return false;

        var pick = _suggestions[Math.Clamp(_selected, 0, _suggestions.Count - 1)];
        var text = _buffer.ToString();
        var space = text.IndexOfAny(Whitespace);
        var tail = space >= 0 ? text[space..].TrimStart() : string.Empty;
        var completed = "/" + pick.Name + " " + tail;

        _buffer.Clear();
        _buffer.Append(completed);
        _cursor = _buffer.Length;
        Draw();
        return true;
    }

    private void ClearSuggestions()
    {
        _suggestions = Array.Empty<SlashCommand>();
        _completionPrefix = null;
        _selected = 0;
    }

    /// <summary>
    /// Recomputes the completion menu from the buffer. Only the command token
    /// (the text between <c>/</c> and the first space) is completed; once the
    /// caret moves past a space the menu closes so arguments are typed normally.
    /// The prefix is cached so a redraw from the animation/status threads does
    /// not reset the user's selection.
    /// </summary>
    private void UpdateSuggestions()
    {
        var prefix = CompletionPrefix();
        if (prefix is null)
        {
            if (_suggestions.Count > 0) ClearSuggestions();
            return;
        }

        if (prefix == _completionPrefix) return;
        _completionPrefix = prefix;
        _selected = 0;
        _suggestions = prefix.Length > 0 && SlashCommands.IsExact(prefix)
            ? Array.Empty<SlashCommand>()
            : SlashCommands.Match(prefix);
    }

    private string? CompletionPrefix()
    {
        if (_buffer.Length == 0 || _buffer[0] != '/') return null;

        var text = _buffer.ToString();
        var space = text.IndexOfAny(Whitespace);
        if (space >= 0 && space < _cursor) return null;

        var end = space >= 0 ? space : text.Length;
        if (_cursor < 1 || _cursor > end) return null;
        return text[1.._cursor];
    }

    /// <summary>Moves the caret one wrapped row up or down, keeping the column where possible.</summary>
    private int MoveVertical(int direction)
    {
        var width = Math.Max(1, Width() - 1);
        var text = _prompt + _buffer;
        var caret = _prompt.Length + _cursor;
        var rows = WrapInput(text, width);
        var row = RowForCaret(rows, caret);
        var target = row + direction;
        if (target < 0 || target >= rows.Count) return _cursor;
        var column = caret - rows[row].Start;
        var targetStart = rows[target].Start;
        var targetLength = rows[target].Text.Length;
        var index = targetStart + Math.Min(column, targetLength);
        return Math.Clamp(index - _prompt.Length, 0, _buffer.Length);
    }

    private void Draw()
    {
        if (!_enabled) return;
        lock (_io)
        {
            var height = Height();
            var width = Width();

            UpdateSuggestions();

            var text = _prompt + _buffer;
            var wrapWidth = Math.Max(1, width - 1);
            var rows = WrapInput(text, wrapWidth);
            var inputRows = ComposerInputRows(rows.Count);
            var visible = Math.Min(_suggestions.Count, SuggestionBudget(height, inputRows));
            var reserved = 1 + inputRows + 1 + visible;
            Console.Write(SaveCursor + BeginSynchronizedUpdate);

            var layoutChanged = width != _drawnWidth || height != _regionHeight;
            if (width != _drawnWidth)
            {
                _banner = _bannerFactory();
            }
            if (layoutChanged || _paintedRows.Length != height + 1)
                _paintedRows = new string[height + 1];
            _drawnWidth = width;
            _regionHeight = height;
            _reservedRows = reserved;
            if (!TryComputeRegion(height, _banner.Count, reserved, out _regionTop, out _regionBottom))
            {
                Console.Write(RestoreCursor + EndSynchronizedUpdate);
                Console.Out.Flush();
                return;
            }

            var frame = new string[height + 1];
            Array.Fill(frame, string.Empty);
            for (var i = 0; i < _banner.Count; i++)
                frame[i + 1] = _banner[i];

            var transcriptHeight = _regionBottom - _regionTop + 1;
            var transcript = _transcript.Visible(transcriptHeight);
            for (var i = 0; i < transcript.Count; i++)
                frame[_regionTop + i] = transcript[i] + Reset;

            var paneWidth = TaskPaneWidth(width);
            if (paneWidth > 0)
            {
                var leftWidth = width - paneWidth - 1;
                var paneRows = RenderTaskPane(_tasks, paneWidth - 2, transcriptHeight);
                for (var i = 0; i < transcriptHeight; i++)
                {
                    var row = _regionTop + i;
                    var left = TextLayout.Truncate(frame[row], Math.Max(1, leftWidth - 1));
                    var padding = Math.Max(0, leftWidth - TextLayout.VisibleWidth(left));
                    frame[row] = left + new string(' ', padding)
                        + TerminalTheme.Muted + "\u2502" + TerminalTheme.Reset
                        + " " + paneRows[i];
                }
            }

            var caret = _prompt.Length + _cursor;
            var caretRow = RowForCaret(rows, caret);
            var dividerRow = Math.Max(1, height - inputRows - 1);
            var firstInputRow = Math.Max(1, height - inputRows);
            var hintRow = height;

            if (visible > 0)
            {
                var windowStart = _selected >= visible ? _selected - visible + 1 : 0;
                if (windowStart + visible > _suggestions.Count)
                    windowStart = Math.Max(0, _suggestions.Count - visible);
                var suggestionStart = dividerRow - visible;
                for (var i = 0; i < visible; i++)
                {
                    var index = windowStart + i;
                    frame[suggestionStart + i] = RenderSuggestion(
                        _suggestions[index], index == _selected, Math.Max(1, width - 1));
                }
            }

            frame[dividerRow] = Dim(Repeat("\u2500", Math.Max(1, width - 1)));
            for (var r = 0; r < rows.Count; r++)
            {
                var input = RenderInputRow(rows[r].Text, rows[r].Start, caret);
                if (_buffer.Length == 0 && r == 0)
                    input += TerminalTheme.Muted + _placeholder + TerminalTheme.Reset;
                frame[firstInputRow + r] = input;
            }
            frame[hintRow] = RenderHint(Math.Max(1, width - 1));

            for (var row = 1; row <= height; row++)
                PaintRow(row, frame[row], width);

            Console.Write(RestoreCursor + EndSynchronizedUpdate);
            Console.Out.Flush();
        }
    }

    /// <summary>Writes a terminal row only when its rendered content changed.</summary>
    private void PaintRow(int row, string content, int width)
    {
        if (row < 1 || row >= _paintedRows.Length) return;
        content = TextLayout.Truncate(content, Math.Max(1, width - 1));
        if (string.Equals(_paintedRows[row], content, StringComparison.Ordinal)) return;

        Console.Write($"\u001b[{row};1H\u001b[2K");
        Console.Write(content);
        _paintedRows[row] = content;
    }

    /// <summary>
    /// How many completion rows fit between the header and the composer while
    /// leaving at least one row of streamed output visible.
    /// </summary>
    private int SuggestionBudget(int height, int inputRows)
    {
        var available = height - _banner.Count - (1 + inputRows + 1) - 1;
        return Math.Clamp(available, 0, MaxSuggestions);
    }

    private static string RenderSuggestion(SlashCommand command, bool selected, int width)
    {
        var label = "  " + ("/" + command.Name).PadRight(16);
        var line = TextLayout.Truncate(label + command.Description, width);
        if (selected) return Inverse + line.PadRight(width) + Reset;

        var shownLabel = TextLayout.Truncate(label, width);
        var remaining = width - TextLayout.VisibleWidth(shownLabel);
        var description = remaining > 0 ? TextLayout.Truncate(command.Description, remaining) : string.Empty;
        return TerminalTheme.Teal + shownLabel + TerminalTheme.Muted + description + TerminalTheme.Reset;
    }

    private int TaskPaneWidth(int terminalWidth)
    {
        if (_tasks.Count == 0) return 0;
        var available = terminalWidth - MinTranscriptWidthWithPane - 1;
        return available < MinTaskPaneWidth
            ? 0
            : Math.Min(PreferredTaskPaneWidth, available);
    }

    internal static IReadOnlyList<string> RenderTaskPane(
        IReadOnlyList<TaskPaneItem> tasks,
        int width,
        int height)
    {
        var rows = new List<string>();
        if (height <= 0) return rows;

        var complete = tasks.Count(task => task.Status == "complete");
        rows.Add(TerminalTheme.Teal + TerminalTheme.Bold
                 + TextLayout.Truncate("Implementation tasks", width)
                 + TerminalTheme.Reset);
        if (rows.Count < height)
            rows.Add(TerminalTheme.Muted + $"{complete}/{tasks.Count} complete" + TerminalTheme.Reset);
        if (rows.Count < height) rows.Add(string.Empty);

        // A list longer than the pane scrolls to keep the current task in view.
        var capacity = height - rows.Count;
        if (capacity > 0 && tasks.Count > capacity)
        {
            var current = tasks.TakeWhile(task => task.Status == "complete").Count();
            for (var index = 0; index < tasks.Count; index++)
                if (tasks[index].Status == "in_progress") current = index;
            var start = Math.Clamp(current - capacity / 3, 0, tasks.Count - capacity);
            tasks = tasks.Skip(start).Take(capacity).ToArray();
        }

        for (var taskIndex = 0; taskIndex < tasks.Count; taskIndex++)
        {
            var task = tasks[taskIndex];
            var (marker, color) = task.Status switch
            {
                "complete" => ("\u2713", TerminalTheme.Mint),
                "in_progress" => ("\u25cf", TerminalTheme.Amber),
                _ => ("\u25cb", TerminalTheme.Muted),
            };
            var prefix = task.Label is null ? $"{marker} {task.Number}. " : $"{marker} {task.Label} ";
            var continuation = new string(' ', TextLayout.VisibleWidth(prefix));
            var titleWidth = Math.Max(1, width - TextLayout.VisibleWidth(prefix));
            var titleRows = TextLayout.Wrap(task.Title, titleWidth);
            if (titleRows.Count == 0) titleRows = new[] { string.Empty };
            var remainingTasks = tasks.Count - taskIndex - 1;
            var availableForTask = Math.Max(1, height - rows.Count - remainingTasks);
            if (availableForTask == 1 && titleRows.Count > 1)
                titleRows = new[] { TextLayout.Truncate(task.Title, titleWidth) };

            if (task.Time is { } time)
                titleRows = AddTime(titleRows.Take(availableForTask).ToList(), time, titleWidth, availableForTask);

            for (var i = 0; i < titleRows.Count && i < availableForTask && rows.Count < height; i++)
                rows.Add(color + (i == 0 ? prefix : continuation) + titleRows[i] + TerminalTheme.Reset);
            if (rows.Count >= height) break;
        }

        while (rows.Count < height) rows.Add(string.Empty);
        return rows;
    }

    /// <summary>Puts a finished task's time at the right of its last row, or on a row of its own.</summary>
    private static List<string> AddTime(List<string> titleRows, string time, int width, int maxRows)
    {
        if (time.Length >= width) return titleRows;
        var room = width - time.Length - 1;
        var last = titleRows[^1];
        if (TextLayout.VisibleWidth(last) > room)
        {
            if (titleRows.Count < maxRows) titleRows.Add(last = string.Empty);
            else last = TextLayout.Truncate(last, room);
        }
        titleRows[^1] = last + new string(' ', width - TextLayout.VisibleWidth(last) - time.Length)
            + TerminalTheme.Muted + time;
        return titleRows;
    }

    private string RenderHint(int width)
    {
        var hintRight = _hintRight;
        if (!_transcript.IsLive)
        {
            var unseen = _transcript.Unseen > 0 ? $" · {_transcript.Unseen} new" : string.Empty;
            hintRight = $"{TerminalTheme.Teal}PgUp/PgDn{TerminalTheme.Reset} {TerminalTheme.Muted}scroll · "
                        + $"{TerminalTheme.Teal}Ctrl+End{TerminalTheme.Reset} {TerminalTheme.Muted}live{unseen}{TerminalTheme.Reset}";
        }

        return ComposeFooter(_hintLeft, hintRight, width);
    }

    internal static string ComposeFooter(string leftText, string middleText, int width)
    {
        var credit = TerminalTheme.Muted + FooterCredit + TerminalTheme.Reset;

        // Preserve status and authorship first; shortcut hints yield space on
        // narrower terminals and disappear before either edge column does.
        var minLeft = Math.Min(TextLayout.VisibleWidth(leftText), 14);
        var creditBudget = Math.Max(0, width - minLeft - 1);
        credit = creditBudget > 0
            ? TextLayout.Truncate(credit, creditBudget) + TerminalTheme.Reset
            : string.Empty;
        var creditWidth = TextLayout.VisibleWidth(credit);
        var middleBudget = Math.Max(0, width - minLeft - creditWidth - 2);
        var middle = middleBudget > 0
            ? TextLayout.Truncate(middleText, middleBudget) + TerminalTheme.Reset
            : string.Empty;
        var middleWidth = TextLayout.VisibleWidth(middle);
        var leftBudget = Math.Max(0, width - middleWidth - creditWidth - 2);
        var left = leftBudget > 0
            ? TextLayout.Truncate(leftText, leftBudget) + TerminalTheme.Reset
            : string.Empty;

        var used = TextLayout.VisibleWidth(left) + middleWidth + creditWidth;
        var spacing = Math.Max(0, width - used);
        if (middleWidth == 0)
            return left + new string(' ', spacing) + credit;

        var firstGap = Math.Max(1, spacing / 2);
        var secondGap = Math.Max(1, spacing - firstGap);
        return left + new string(' ', firstGap) + middle + new string(' ', secondGap) + credit;
    }

    private string RenderInputRow(string row, int rowStart, int caret)
    {
        var sb = new StringBuilder();
        var promptLength = _prompt.Length;
        bool? currentMint = null;

        void SetColor(bool mint)
        {
            if (currentMint == mint) return;
            sb.Append(mint ? TerminalTheme.Mint : TerminalTheme.Neutral);
            currentMint = mint;
        }

        for (var i = 0; i <= row.Length; i++)
        {
            var global = rowStart + i;
            if (i == row.Length)
            {
                if (caret == global)
                {
                    sb.Append(Inverse).Append(' ').Append(Reset);
                    currentMint = null;
                }
                break;
            }

            var isPrompt = global < promptLength;
            SetColor(isPrompt);
            if (global == caret)
            {
                sb.Append(Inverse).Append(row[i]).Append(Reset);
                currentMint = null;
            }
            else
            {
                sb.Append(row[i]);
            }
        }

        if (currentMint is not null) sb.Append(TerminalTheme.Reset);
        return sb.ToString();
    }

    private static string Dim(string value) => TerminalTheme.Dim + value + TerminalTheme.Reset;

    private static string Repeat(string value, int count)
        => count <= 0 ? string.Empty : string.Concat(Enumerable.Repeat(value, count));

    /// <summary>
    /// Splits the composer text into visual rows, hard-wrapping each logical
    /// line (including explicit newlines) at the available width and recording
    /// the absolute character offset of each row so the caret can be placed.
    /// </summary>
    private static List<(string Text, int Start)> WrapInput(string text, int width)
    {
        var rows = new List<(string, int)>();
        var offset = 0;
        foreach (var segment in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (segment.Length == 0)
            {
                rows.Add((string.Empty, offset));
                offset++;
                continue;
            }

            var position = 0;
            while (position < segment.Length)
            {
                var take = Math.Min(width, segment.Length - position);
                rows.Add((segment.Substring(position, take), offset + position));
                position += take;
            }
            offset += segment.Length + 1;
        }

        if (rows.Count == 0) rows.Add((string.Empty, 0));
        return rows;
    }

    private static int RowForCaret(List<(string Text, int Start)> rows, int caret)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
            if (caret >= rows[i].Start) return i;
        return 0;
    }

    internal static bool TryComputeRegion(int height, int bannerRows, int reserved, out int top, out int bottom)
    {
        var maxOutput = height - bannerRows - reserved;
        if (maxOutput < 1)
        {
            top = 0;
            bottom = 0;
            return false;
        }

        top = bannerRows + 1;
        bottom = height - reserved;
        return true;
    }

    internal static int ComposerInputRows(int contentRows)
        => Math.Max(DefaultInputRows, contentRows);

    /// <summary>Leaves the alternate screen and restores the terminal.</summary>
    public void Stop()
    {
        if (!_enabled) return;
        _enabled = false;

        lock (_io)
        {
            Console.Write(ResetScrollRegion);
            Console.Write(ShowCursor);
            if (_alternateScreen)
            {
                Console.Write(ExitAlternateScreen);
                _alternateScreen = false;
            }
            _paintedRows = Array.Empty<string>();
            Console.Out.Flush();
        }
    }

    private static int Height()
    {
        try { return Console.WindowHeight; }
        catch { return 24; }
    }

    private static int Width()
    {
        try { return Console.WindowWidth; }
        catch { return 80; }
    }
}

/// <summary>A row in the task pane. <paramref name="Label"/> replaces the plain number, for example "1.2".</summary>
internal sealed record TaskPaneItem(int Number, string Title, string Status, string? Label = null, string? Time = null);

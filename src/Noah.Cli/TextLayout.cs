using System.Globalization;
using System.Text;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Noah.Core.Tests")]

namespace Noah.Cli;

/// <summary>
/// Terminal-aware text helpers shared by the header, the stream renderer and
/// the composer. Everything here works on visible cell widths (ANSI sequences
/// and combining marks count as zero, wide runes as two) so wrapping, padding
/// and truncation stay aligned even when colours are embedded.
/// </summary>
internal static class TextLayout
{
    /// <summary>
    /// Wraps <paramref name="text"/> to <paramref name="width"/> visible cells.
    /// Prose wraps on word boundaries; fenced code (``` / ~~~) is preserved and
    /// only hard-broken when a line cannot fit; unbroken runs of characters are
    /// hard-broken so they never overflow. Explicit newlines are preserved and
    /// blank lines are kept.
    /// </summary>
    public static IReadOnlyList<string> Wrap(string text, int width)
    {
        width = Math.Max(1, width);
        var output = new List<string>();
        if (text.Length == 0)
        {
            output.Add(string.Empty);
            return output;
        }

        var inFence = false;
        foreach (var logical in SplitLines(text))
        {
            var trimmed = logical.TrimStart();
            var isFence = trimmed.StartsWith("```", StringComparison.Ordinal)
                          || trimmed.StartsWith("~~~", StringComparison.Ordinal);
            if (isFence)
            {
                HardWrap(output, logical, width);
                inFence = !inFence;
                continue;
            }

            if (inFence) HardWrap(output, logical, width);
            else WordWrap(output, logical, width);
        }

        return output;
    }

    /// <summary>
    /// Wraps without collapsing or reflowing whitespace. Intended for code and
    /// other preformatted terminal content.
    /// </summary>
    public static IReadOnlyList<string> WrapPreservingWhitespace(string text, int width)
    {
        width = Math.Max(1, width);
        var output = new List<string>();
        foreach (var line in SplitLines(text)) HardWrap(output, line, width);
        return output;
    }

    /// <summary>Visible cell width of <paramref name="text"/> (ANSI-aware).</summary>
    public static int VisibleWidth(string text)
    {
        var width = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (TryReadAnsi(text, i, out var end))
            {
                i = end;
                continue;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done)
            {
                i++;
                continue;
            }

            width += RuneWidth(rune.Value);
            i += consumed;
        }
        return width;
    }

    /// <summary>
    /// Truncates <paramref name="text"/> to <paramref name="maxWidth"/> visible
    /// cells, appending an ellipsis when anything was dropped. ANSI sequences are
    /// preserved.
    /// </summary>
    public static string Truncate(string text, int maxWidth, string ellipsis = "\u2026")
    {
        maxWidth = Math.Max(0, maxWidth);
        if (VisibleWidth(text) <= maxWidth) return text;

        var target = Math.Max(0, maxWidth - VisibleWidth(ellipsis));
        var sb = new StringBuilder();
        var width = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (TryReadAnsi(text, i, out var end))
            {
                sb.Append(text, i, end - i);
                i = end;
                continue;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) { i++; continue; }

            var rw = RuneWidth(rune.Value);
            if (width + rw > target) break;
            sb.Append(text, i, consumed);
            width += rw;
            i += consumed;
        }
        sb.Append(ellipsis);
        return sb.ToString();
    }

    /// <summary>
    /// Returns the index at which <paramref name="text"/> should be broken to
    /// fit <paramref name="width"/> visible cells, preferring the last word
    /// boundary that fits and falling back to a hard break for unbroken runs.
    /// </summary>
    public static int BreakIndex(string text, int width)
    {
        width = Math.Max(1, width);
        var cells = 0;
        var lastSpace = -1;
        var i = 0;
        while (i < text.Length)
        {
            if (TryReadAnsi(text, i, out var end))
            {
                i = end;
                continue;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) { i++; continue; }

            if (rune.Value is ' ' or '\t') lastSpace = i;
            if (cells + RuneWidth(rune.Value) > width)
                return lastSpace > 0 ? lastSpace : Math.Max(1, i);
            cells += RuneWidth(rune.Value);
            i += consumed;
        }
        return text.Length;
    }

    /// <summary>
    /// Shortens a filesystem path to fit <paramref name="maxWidth"/> by dropping
    /// leading segments while retaining the useful directory suffix. A leading
    /// home directory is collapsed to <c>~</c> first.
    /// </summary>
    public static string ShortenPath(string path, int maxWidth)
    {
        maxWidth = Math.Max(1, maxWidth);
        if (string.IsNullOrEmpty(path)) return path;

        var display = CollapseHome(path);
        if (VisibleWidth(display) <= maxWidth) return display;

        var separator = Path.DirectorySeparatorChar;
        var parts = display.Split(new[] { separator, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Truncate(display, maxWidth);

        var kept = new List<string>();
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            kept.Insert(0, parts[i]);
            var candidate = "\u2026" + separator + string.Join(separator, kept);
            if (VisibleWidth(candidate) > maxWidth)
            {
                kept.RemoveAt(0);
                break;
            }
        }

        if (kept.Count == 0) return Truncate(display, maxWidth);
        var result = "\u2026" + separator + string.Join(separator, kept);
        return VisibleWidth(result) <= maxWidth ? result : Truncate(result, maxWidth);
    }

    private static string CollapseHome(string path)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return path;
            home = home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (path.Length == home.Length && path.Equals(home, StringComparison.Ordinal))
                return "~";
            if (path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return "~" + path[home.Length..];
        }
        catch
        {
            // Environment lookups can fail on trimmed platforms; fall through.
        }
        return path;
    }

    /// <summary>
    /// Pads or truncates <paramref name="text"/> to exactly
    /// <paramref name="width"/> visible cells (used for two-column hint rows).
    /// </summary>
    public static string PadTo(string text, int width)
    {
        var visible = VisibleWidth(text);
        if (visible == width) return text;
        if (visible > width) return Truncate(text, width);
        return text + new string(' ', width - visible);
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return normalized.Split('\n');
    }

    private static void WordWrap(List<string> output, string line, int width)
    {
        if (line.Length == 0)
        {
            output.Add(string.Empty);
            return;
        }

        var indentLength = 0;
        while (indentLength < line.Length && (line[indentLength] == ' ' || line[indentLength] == '\t'))
            indentLength++;
        var prefix = line[..indentLength].Replace("\t", "    ");
        var body = line[indentLength..];
        if (body.Length == 0)
        {
            output.Add(prefix.TrimEnd());
            return;
        }

        var current = prefix;
        var hasWord = false;
        foreach (var word in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = hasWord ? " " : string.Empty;
            if (VisibleWidth(current + separator + word) <= width)
            {
                current += separator + word;
                hasWord = true;
                continue;
            }

            if (hasWord)
            {
                output.Add(current);
                current = prefix;
                hasWord = false;
            }

            var remaining = word;
            var room = Math.Max(1, width - VisibleWidth(prefix));
            while (VisibleWidth(remaining) > room)
            {
                output.Add(prefix + Slice(remaining, room));
                remaining = remaining[SliceLength(remaining, room)..];
            }
            current = prefix + remaining;
            hasWord = true;
        }
        output.Add(current);
    }

    private static void HardWrap(List<string> output, string line, int width)
    {
        if (line.Length == 0)
        {
            output.Add(string.Empty);
            return;
        }

        var remaining = line;
        while (VisibleWidth(remaining) > width)
        {
            var take = SliceLength(remaining, width);
            output.Add(remaining[..take]);
            remaining = remaining[take..];
        }
        output.Add(remaining);
    }

    private static string Slice(string text, int maxCells)
        => text[..SliceLength(text, maxCells)];

    /// <summary>Number of UTF-16 chars covering at most <paramref name="maxCells"/> visible cells.</summary>
    private static int SliceLength(string text, int maxCells)
    {
        var cells = 0;
        var i = 0;
        while (i < text.Length && cells < maxCells)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) break;
            cells += RuneWidth(rune.Value);
            i += consumed;
        }
        return Math.Max(1, i);
    }

    private static bool TryReadAnsi(string text, int index, out int end)
    {
        end = index;
        if (text[index] != '\u001b') return false;

        var i = index + 1;
        if (i >= text.Length) return false;

        if (text[i] == '[')
        {
            i++;
            while (i < text.Length && text[i] >= '\u0020' && text[i] <= '\u003f') i++;
            if (i < text.Length) i++;
            end = i;
            return true;
        }

        if (text[i] == ']')
        {
            i++;
            while (i < text.Length && text[i] != '\a') i++;
            if (i < text.Length) i++;
            end = i;
            return true;
        }

        end = index + 2;
        return true;
    }

    private static int RuneWidth(int codePoint)
    {
        if (codePoint == 0) return 0;
        if (codePoint < 0x20 || (codePoint >= 0x7f && codePoint < 0xa0)) return 0;

        // Combining marks and other zero-width characters.
        var category = CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(codePoint), 0);
        if (category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format)
            return 0;

        // East Asian Wide / Fullwidth and emoji presentation.
        if (IsWide(codePoint)) return 2;
        return 1;
    }

    private static bool IsWide(int cp) => cp switch
    {
        >= 0x1100 and <= 0x115F => true,
        >= 0x2E80 and <= 0x303E => true,
        >= 0x3041 and <= 0x33FF => true,
        >= 0x3400 and <= 0x4DBF => true,
        >= 0x4E00 and <= 0x9FFF => true,
        >= 0xA000 and <= 0xA4CF => true,
        >= 0xAC00 and <= 0xD7A3 => true,
        >= 0xF900 and <= 0xFAFF => true,
        >= 0xFE30 and <= 0xFE6F => true,
        >= 0xFF00 and <= 0xFF60 => true,
        >= 0xFFE0 and <= 0xFFE6 => true,
        >= 0x1F300 and <= 0x1FAFF => true,
        >= 0x20000 and <= 0x3FFFD => true,
        _ => false,
    };
}

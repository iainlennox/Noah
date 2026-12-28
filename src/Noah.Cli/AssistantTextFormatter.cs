using System.Text;

namespace Noah.Cli;

/// <summary>
/// A deliberately small, line-oriented Markdown formatter for assistant output.
/// It makes the structures models use most often scannable without turning the
/// CLI into a Markdown engine or delaying streamed output until a message ends.
/// </summary>
internal sealed class AssistantTextFormatter
{
    private static readonly string[] RainFrames =
    {
        "..", ":.", "+:", "*+", "#*", "@#", "#@", "*#", "+*", ":+",
    };

    internal enum LineKind { Paragraph, Heading, Bullet, Numbered, Quote, Fence, Code, Rule, Blank }

    internal readonly record struct ParsedLine(LineKind Kind, string Content, string Prefix = "", string Language = "");

    private bool _inCodeBlock;

    public void Reset() => _inCodeBlock = false;

    public bool IsCodeLine(string line) => Parse(line, updateState: false).Kind == LineKind.Code;

    internal ParsedLine Parse(string line, bool updateState = true)
    {
        line = line.TrimEnd('\r');
        var trimmed = line.TrimStart();

        if (trimmed.StartsWith("```", StringComparison.Ordinal)
            || trimmed.StartsWith("~~~", StringComparison.Ordinal))
        {
            var language = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
            var parsed = new ParsedLine(LineKind.Fence, string.Empty, Language: language);
            if (updateState) _inCodeBlock = !_inCodeBlock;
            return parsed;
        }

        if (_inCodeBlock) return new ParsedLine(LineKind.Code, line);
        if (line.Length == 0) return new ParsedLine(LineKind.Blank, string.Empty);

        var headingLevel = 0;
        while (headingLevel < trimmed.Length && headingLevel < 6 && trimmed[headingLevel] == '#')
            headingLevel++;
        if (headingLevel > 0 && headingLevel < trimmed.Length && trimmed[headingLevel] == ' ')
            return new ParsedLine(LineKind.Heading, trimmed[(headingLevel + 1)..].Trim(), new string('#', headingLevel));

        if (trimmed.Length >= 2 && trimmed[1] == ' ' && trimmed[0] is '-' or '*' or '+')
            return new ParsedLine(LineKind.Bullet, trimmed[2..].Trim(), "•");

        var markerEnd = 0;
        while (markerEnd < trimmed.Length && char.IsDigit(trimmed[markerEnd])) markerEnd++;
        if (markerEnd is > 0 and <= 6
            && markerEnd + 1 < trimmed.Length
            && trimmed[markerEnd] is '.' or ')'
            && trimmed[markerEnd + 1] == ' ')
        {
            var marker = trimmed[..(markerEnd + 1)];
            return new ParsedLine(LineKind.Numbered, trimmed[(markerEnd + 2)..].Trim(), marker);
        }

        if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            return new ParsedLine(LineKind.Quote, trimmed[2..].Trim(), "│");

        if (IsRule(trimmed)) return new ParsedLine(LineKind.Rule, string.Empty);
        return new ParsedLine(LineKind.Paragraph, line.Trim());
    }

    public IReadOnlyList<string> RenderLine(
        string line,
        int width,
        bool updateState = true,
        int animationFrame = -1)
    {
        width = Math.Max(1, width);
        var parsed = Parse(line, updateState);
        if (width < 8)
        {
            var compact = parsed.Kind == LineKind.Fence
                ? (parsed.Language.Length == 0 ? "code" : parsed.Language)
                : parsed.Content;
            return parsed.Kind == LineKind.Code
                ? TextLayout.WrapPreservingWhitespace(compact, width)
                : TextLayout.Wrap(compact, width);
        }
        return parsed.Kind switch
        {
            LineKind.Blank => new[] { string.Empty },
            LineKind.Fence => new[] { RenderFence(parsed.Language, updateState ? !_inCodeBlock : _inCodeBlock, width) },
            LineKind.Code => RenderCode(parsed.Content, width, animationFrame),
            LineKind.Heading => RenderWrapped(parsed.Content, "  ", "  ", width,
                TerminalTheme.Bold + TerminalTheme.Amber),
            LineKind.Bullet => RenderWrapped(parsed.Content, $"  {TerminalTheme.Teal}•{TerminalTheme.Reset} ", "    ", width,
                TerminalTheme.Neutral),
            LineKind.Numbered => RenderWrapped(parsed.Content, $"  {TerminalTheme.Teal}{parsed.Prefix}{TerminalTheme.Reset} ",
                new string(' ', parsed.Prefix.Length + 3), width, TerminalTheme.Neutral),
            LineKind.Quote => RenderWrapped(parsed.Content, $"  {TerminalTheme.Teal}│{TerminalTheme.Reset} ", "    ", width,
                TerminalTheme.Italic + TerminalTheme.Muted),
            LineKind.Rule => new[] { $"  {TerminalTheme.Dim}{TerminalTheme.Muted}{new string('─', Math.Min(32, width - 2))}{TerminalTheme.Reset}" },
            _ => RenderWrapped(parsed.Content, "  ", "  ", width, TerminalTheme.Neutral),
        };
    }

    private static string RenderFence(string language, bool closing, int width)
    {
        if (closing) return $"  {TerminalTheme.Muted}└─{TerminalTheme.Reset}";
        var label = language.Length == 0 ? "code" : language;
        label = TextLayout.Truncate(label, Math.Max(1, width - 5));
        return $"  {TerminalTheme.Muted}┌─ {TerminalTheme.Teal}{label}{TerminalTheme.Reset}";
    }

    private static IReadOnlyList<string> RenderCode(string content, int width, int animationFrame)
    {
        const string plainPrefix = "   │ ";
        var rows = TextLayout.WrapPreservingWhitespace(content, Math.Max(1, width - plainPrefix.Length));
        return rows.Select((row, index) =>
        {
            if (animationFrame < 0)
                return $"   {TerminalTheme.Muted}│{TerminalTheme.Reset} {TerminalTheme.Neutral}{row}{TerminalTheme.Reset}";

            var rain = RainFrames[(animationFrame + index * 2) % RainFrames.Length];
            return $" {TerminalTheme.Dim}{TerminalTheme.MatrixGreen}{rain}{TerminalTheme.Reset}" +
                   $"{TerminalTheme.MatrixGreen}│{TerminalTheme.Reset} {TerminalTheme.Neutral}{row}{TerminalTheme.Reset}";
        }).ToArray();
    }

    private static IReadOnlyList<string> RenderWrapped(
        string content,
        string firstPrefix,
        string continuationPrefix,
        int width,
        string style)
    {
        var firstWidth = TextLayout.VisibleWidth(firstPrefix);
        var continuationWidth = TextLayout.VisibleWidth(continuationPrefix);
        var contentWidth = Math.Max(1, width - Math.Max(firstWidth, continuationWidth));
        var rows = TextLayout.Wrap(content, contentWidth);
        var output = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var prefix = i == 0 ? firstPrefix : continuationPrefix;
            output[i] = prefix + style + StyleInline(rows[i], style) + TerminalTheme.Reset;
        }
        return output;
    }

    private static string StyleInline(string text, string baseStyle)
    {
        var output = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            if (TrySpan(text, i, "**", out var boldEnd) || TrySpan(text, i, "__", out boldEnd))
            {
                output.Append(TerminalTheme.Bold).Append(text, i + 2, boldEnd - i - 2).Append(TerminalTheme.Reset).Append(baseStyle);
                i = boldEnd + 2;
                continue;
            }

            if (text[i] == '`' && TrySpan(text, i, "`", out var codeEnd))
            {
                output.Append(TerminalTheme.Amber).Append(text, i + 1, codeEnd - i - 1).Append(TerminalTheme.Reset).Append(baseStyle);
                i = codeEnd + 1;
                continue;
            }

            output.Append(text[i++]);
        }
        return output.ToString();
    }

    private static bool TrySpan(string text, int start, string marker, out int end)
    {
        end = -1;
        if (!text.AsSpan(start).StartsWith(marker, StringComparison.Ordinal)) return false;
        end = text.IndexOf(marker, start + marker.Length, StringComparison.Ordinal);
        return end > start + marker.Length;
    }

    private static bool IsRule(string line)
    {
        if (line.Length < 3) return false;
        var marker = line[0];
        if (marker is not '-' and not '*' and not '_') return false;
        return line.All(c => c == marker || c == ' ');
    }
}

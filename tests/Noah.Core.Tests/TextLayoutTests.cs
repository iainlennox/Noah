using Noah.Cli;

namespace Noah.Core.Tests;

public class TextLayoutTests
{
    [Fact]
    public void Wrap_KeepsShortLineUnchanged()
    {
        var rows = TextLayout.Wrap("hello world", 40);
        Assert.Equal(new[] { "hello world" }, rows);
    }

    [Fact]
    public void Wrap_BreaksProseAtWordBoundaries()
    {
        var rows = TextLayout.Wrap("the quick brown fox jumps over the lazy dog", 12);

        Assert.All(rows, row => Assert.True(TextLayout.VisibleWidth(row) <= 12, $"'{row}' too wide"));
        Assert.Equal("the quick", rows[0]);
        Assert.Equal("brown fox", rows[1]);
        Assert.DoesNotContain(rows, row => row.EndsWith("bro") || row.StartsWith("wn"));
    }

    [Fact]
    public void Wrap_HardBreaksUnbrokenStrings()
    {
        var rows = TextLayout.Wrap(new string('x', 25), 10);

        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.True(row.Length <= 10));
        Assert.Equal(new string('x', 10), rows[0]);
        Assert.Equal(new string('x', 5), rows[2]);
    }

    [Fact]
    public void Wrap_PreservesCodeBlockSpacing()
    {
        var text = "before\n```\nvar x = 1;   // keep   spacing\n```\nafter";
        var rows = TextLayout.Wrap(text, 40);

        Assert.Contains("var x = 1;   // keep   spacing", rows);
        Assert.Equal("before", rows[0]);
        Assert.Equal("after", rows[^1]);
    }

    [Fact]
    public void Wrap_PreservesExplicitNewlinesAndBlankLines()
    {
        var rows = TextLayout.Wrap("a\n\nb", 20);
        Assert.Equal(new[] { "a", "", "b" }, rows);
    }

    [Fact]
    public void Wrap_HandlesEmptyText()
    {
        Assert.Equal(new[] { "" }, TextLayout.Wrap(string.Empty, 20));
    }

    [Fact]
    public void WrapPreservingWhitespace_DoesNotCollapseCodeSpacing()
    {
        var rows = TextLayout.WrapPreservingWhitespace("  one   two", 8);

        Assert.Equal(new[] { "  one   ", "two" }, rows);
    }

    [Theory]
    [InlineData("## Result", "Heading", "Result")]
    [InlineData("- first item", "Bullet", "first item")]
    [InlineData("12. next item", "Numbered", "next item")]
    [InlineData("> note", "Quote", "note")]
    [InlineData("plain prose", "Paragraph", "plain prose")]
    public void AssistantFormatter_RecognizesCommonMarkdown(
        string input,
        string kind,
        string content)
    {
        var parsed = new AssistantTextFormatter().Parse(input);

        Assert.Equal(kind, parsed.Kind.ToString());
        Assert.Equal(content, parsed.Content);
    }

    [Fact]
    public void AssistantFormatter_TracksFencedCode()
    {
        var formatter = new AssistantTextFormatter();

        Assert.Equal(AssistantTextFormatter.LineKind.Fence, formatter.Parse("```csharp").Kind);
        Assert.Equal(AssistantTextFormatter.LineKind.Code, formatter.Parse("  var x = 1;").Kind);
        Assert.Equal(AssistantTextFormatter.LineKind.Fence, formatter.Parse("```").Kind);
        Assert.Equal(AssistantTextFormatter.LineKind.Paragraph, formatter.Parse("done").Kind);
    }

    [Fact]
    public void AssistantFormatter_ActiveCodeGutterDoesNotChangeWidth()
    {
        var formatter = new AssistantTextFormatter();
        formatter.Parse("```csharp");

        var settled = formatter.RenderLine("var answer = 42;", 30, updateState: false)[0];
        var active = formatter.RenderLine("var answer = 42;", 30, updateState: false, animationFrame: 0)[0];

        Assert.Equal(TextLayout.VisibleWidth(settled), TextLayout.VisibleWidth(active));
        Assert.True(TextLayout.VisibleWidth(active) <= 30);
        Assert.Contains("var answer = 42;", active);
    }

    [Fact]
    public void AssistantFormatter_ActiveCodeGutterChangesBetweenFrames()
    {
        var formatter = new AssistantTextFormatter();
        formatter.Parse("```csharp");

        var first = formatter.RenderLine("var answer = 42;", 30, updateState: false, animationFrame: 0)[0];
        var second = formatter.RenderLine("var answer = 42;", 30, updateState: false, animationFrame: 1)[0];

        Assert.NotEqual(first, second);
        Assert.Equal(TextLayout.VisibleWidth(first), TextLayout.VisibleWidth(second));
    }

    [Fact]
    public void AssistantFormatter_UsesHangingIndentForWrappedBullets()
    {
        var rows = new AssistantTextFormatter().RenderLine("- one two three four", 12);

        Assert.True(rows.Count > 1);
        Assert.StartsWith("  ", rows[0]);
        Assert.StartsWith("    ", rows[1]);
        Assert.All(rows, row => Assert.True(TextLayout.VisibleWidth(row) <= 12));
    }

    [Fact]
    public void AssistantFormatter_StaysWithinVeryNarrowWidths()
    {
        var rows = new AssistantTextFormatter().RenderLine("- abcdef", 3);

        Assert.All(rows, row => Assert.True(TextLayout.VisibleWidth(row) <= 3));
    }

    [Fact]
    public void VisibleWidth_IgnoresAnsiSequences()
    {
        const string colored = "\u001b[38;2;1;2;3mhello\u001b[0m";
        Assert.Equal(5, TextLayout.VisibleWidth(colored));
    }

    [Fact]
    public void Truncate_AddsEllipsisWhenOverBudget()
    {
        var result = TextLayout.Truncate("abcdefghij", 5);
        Assert.Equal(5, TextLayout.VisibleWidth(result));
        Assert.EndsWith("\u2026", result);
    }

    [Fact]
    public void Truncate_KeepsAnsiAndResets()
    {
        const string colored = "\u001b[32mabcdef\u001b[0m";
        var result = TextLayout.Truncate(colored, 4);
        Assert.Equal(4, TextLayout.VisibleWidth(result));
    }

    [Fact]
    public void ShortenPath_RetainsUsefulSuffix()
    {
        var result = TextLayout.ShortenPath("/home/user/Work/IRLdemos/helloworld", 16);
        Assert.True(TextLayout.VisibleWidth(result) <= 16);
        Assert.EndsWith("helloworld", result);
        Assert.StartsWith("\u2026", result);
    }

    [Fact]
    public void ShortenPath_CollapsesHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return;

        var result = TextLayout.ShortenPath(Path.Combine(home, "Work", "demo"), 80);
        Assert.StartsWith("~", result);
    }

    [Fact]
    public void BreakIndex_PrefersWhitespaceBoundary()
    {
        Assert.Equal(5, TextLayout.BreakIndex("hello world again", 9));
        Assert.Equal(6, TextLayout.BreakIndex("hello  worldxx", 12));
    }

    [Fact]
    public void BreakIndex_HardBreaksWhenNoWhitespace()
    {
        Assert.Equal(9, TextLayout.BreakIndex(new string('x', 20), 9));
    }
}

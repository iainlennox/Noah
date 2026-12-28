using Noah.Cli;

namespace Noah.Core.Tests;

public class BottomInputAreaTests
{
    [Fact]
    public void Composer_DefaultsToThreeInputRows()
    {
        Assert.Equal(3, BottomInputArea.ComposerInputRows(contentRows: 1));
        Assert.Equal(4, BottomInputArea.ComposerInputRows(contentRows: 4));
    }

    [Fact]
    public void Composer_PlaceholderCanReflectTheActiveSkill()
    {
        var input = new BottomInputArea(new object());

        input.SetPlaceholder("What do you want this Business Central extension to do?");

        Assert.Equal("What do you want this Business Central extension to do?", input.PlaceholderText);

        input.SetPlaceholder(null);

        Assert.Equal(BottomInputArea.DefaultPlaceholder, input.PlaceholderText);
    }

    [Fact]
    public void TranscriptRegion_StartsBelowPersistentHeader()
    {
        var valid = BottomInputArea.TryComputeRegion(
            height: 24,
            bannerRows: 3,
            reserved: 3,
            out var top,
            out var bottom);

        Assert.True(valid);
        Assert.Equal(4, top);
        Assert.Equal(21, bottom);
    }

    [Fact]
    public void TranscriptRegion_RejectsTerminalWithoutRoomBelowBanner()
    {
        var valid = BottomInputArea.TryComputeRegion(
            height: 6,
            bannerRows: 3,
            reserved: 3,
            out var top,
            out var bottom);

        Assert.False(valid);
        Assert.Equal(0, top);
        Assert.Equal(0, bottom);
    }

    [Fact]
    public void TaskPane_RendersProgressAndCurrentStatuses()
    {
        var rows = BottomInputArea.RenderTaskPane(
            new[]
            {
                new TaskPaneItem(1, "Create table extension", "complete"),
                new TaskPaneItem(2, "Add validation subscriber", "in_progress"),
                new TaskPaneItem(3, "Compile and test", "pending"),
            },
            width: 30,
            height: 8);

        Assert.Equal(8, rows.Count);
        Assert.Contains("Implementation tasks", rows[0]);
        Assert.Contains("1/3 complete", rows[1]);
        Assert.Contains("✓ 1. Create table extension", rows[3]);
        Assert.Contains("● 2. Add validation subscriber", rows[4]);
        Assert.Contains("○ 3. Compile and test", rows[5]);
    }

    [Fact]
    public void TaskPane_WrapsLongTitlesUnderTheirLabel()
    {
        var rows = BottomInputArea.RenderTaskPane(
            new[] { new TaskPaneItem(1, "Implement a deliberately long validation rule", "pending") },
            width: 20,
            height: 8);

        Assert.Contains("○ 1. Implement a", rows[3]);
        Assert.Contains("     deliberately", rows[4]);
        Assert.Contains("     long validation", rows[5]);
    }

    [Fact]
    public void TaskPane_PreservesOneRowForEveryTaskWhenHeightIsTight()
    {
        var rows = BottomInputArea.RenderTaskPane(
            new[]
            {
                new TaskPaneItem(1, "A long first task that would normally wrap", "complete"),
                new TaskPaneItem(2, "A long second task that would normally wrap", "in_progress"),
                new TaskPaneItem(3, "Final verification", "pending"),
            },
            width: 22,
            height: 6);

        Assert.Contains("✓ 1.", rows[3]);
        Assert.Contains("● 2.", rows[4]);
        Assert.Contains("○ 3.", rows[5]);
    }

    [Fact]
    public void Footer_RightAlignsAuthorCreditAndKeepsItWhenHintsCompress()
    {
        var footer = BottomInputArea.ComposeFooter(
            "Ready",
            "Enter send · Ctrl+J newline · / commands",
            width: 52);

        Assert.Contains("Iain Rae Lennox", footer);
        Assert.True(TextLayout.VisibleWidth(footer) <= 52);
    }

    [Fact]
    public void TaskPane_RightAlignsTimesWithoutLosingRows()
    {
        TaskPaneItem[] tasks =
        [
            new(1, "Short", "complete", Time: "45s"),
            new(2, "Create the whole project", "complete", Time: "1h 04m"),
            new(3, "Next", "in_progress"),
        ];

        var roomy = BottomInputArea.RenderTaskPane(tasks, width: 30, height: 9).Select(Plain).ToArray();
        Assert.Equal("\u2713 1. Short" + new string(' ', 17) + "45s", roomy[3]);
        Assert.Equal("\u2713 2. Create the whole project", roomy[4]);
        Assert.Equal(new string(' ', 24) + "1h 04m", roomy[5]);
        Assert.StartsWith("\u25cf 3. Next", roomy[6]);

        var tight = BottomInputArea.RenderTaskPane(tasks, width: 30, height: 6).Select(Plain).ToArray();
        Assert.EndsWith(" 1h 04m", tight[4]);
        Assert.StartsWith("\u25cf 3. Next", tight[5]);
        Assert.All(tight, row => Assert.True(TextLayout.VisibleWidth(row) <= 30));

        static string Plain(string row) => System.Text.RegularExpressions.Regex.Replace(row, "\u001b\\[[0-9;]*m", string.Empty);
    }
}

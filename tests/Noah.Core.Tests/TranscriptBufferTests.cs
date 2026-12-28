using Noah.Cli;

namespace Noah.Core.Tests;

public class TranscriptBufferTests
{
    [Fact]
    public void LiveViewport_ShowsNewestRows()
    {
        var transcript = new TranscriptBuffer();
        transcript.Append(Enumerable.Range(1, 10).Select(number => $"line {number}"));

        Assert.Equal(new[] { "line 7", "line 8", "line 9", "line 10" }, transcript.Visible(4));
    }

    [Fact]
    public void Paging_PreservesComposerStyleHomeAndEndNavigation()
    {
        var transcript = new TranscriptBuffer();
        transcript.Append(Enumerable.Range(1, 10).Select(number => $"line {number}"));

        transcript.PageUp(4);
        Assert.Equal(new[] { "line 5", "line 6", "line 7", "line 8" }, transcript.Visible(4));

        transcript.GoToTop(4);
        Assert.Equal(new[] { "line 1", "line 2", "line 3", "line 4" }, transcript.Visible(4));

        transcript.GoLive();
        Assert.Equal(new[] { "line 7", "line 8", "line 9", "line 10" }, transcript.Visible(4));
    }

    [Fact]
    public void NewCommittedRows_DoNotMoveScrolledViewport()
    {
        var transcript = new TranscriptBuffer();
        transcript.Append(Enumerable.Range(1, 10).Select(number => $"line {number}"));
        transcript.PageUp(4);
        var before = transcript.Visible(4);

        transcript.SetTail(new[] { "streaming" });
        transcript.CommitTail(new[] { "line 11" });

        Assert.Equal(before, transcript.Visible(4));
        Assert.Equal(1, transcript.Unseen);
    }

    [Fact]
    public void Capacity_DropsOnlyOldestRows()
    {
        var transcript = new TranscriptBuffer(capacity: 3);

        transcript.Append(new[] { "one", "two", "three", "four" });

        Assert.Equal(new[] { "two", "three", "four" }, transcript.Visible(10));
    }
}

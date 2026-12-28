using Noah.Cli;

namespace Noah.Core.Tests;

public class SpectreUserInterfaceTests
{
    [Fact]
    public async Task SelectAsync_UsesEmbeddedHandlerWithoutLeavingTheTui()
    {
        var stopped = false;
        var restarted = false;
        var ui = new SpectreUserInterface
        {
            BeforePrompt = () => stopped = true,
            AfterPrompt = () => restarted = true,
            SelectHandler = (prompt, options, ct) => Task.FromResult(1),
        };

        var selected = await ui.SelectAsync("Choose", new[] { "First", "Second" });

        Assert.Equal("Second", selected);
        Assert.False(stopped);
        Assert.False(restarted);
    }

    [Fact]
    public async Task InputAsync_UsesEmbeddedHandler()
    {
        var ui = new SpectreUserInterface
        {
            InputHandler = (prompt, defaultValue, ct) => Task.FromResult("composer answer"),
        };

        var answer = await ui.InputAsync("Question");

        Assert.Equal("composer answer", answer);
    }
}

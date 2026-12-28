using Noah.Cli;
using Spectre.Console;

namespace Noah.Core.Tests;

public class HelpTextTests
{
    [Fact]
    public void Table_RendersWithoutMarkupErrors()
    {
        var table = HelpText.Table();
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = 120;

        var exception = Record.Exception(() => console.Write(table));

        Assert.Null(exception);
        // Bracketed argument hints must survive as literal text.
        Assert.Contains("/model [name]", writer.ToString());
    }

    [Fact]
    public void TreeLabel_RendersWithoutMarkupErrors()
    {
        var tree = new Tree("[#67e8f9]session tree[/]");
        tree.AddNode(TreeText.Label(Guid.NewGuid(), 2, null, current: true));
        tree.AddNode(TreeText.Label(Guid.NewGuid(), 5, "feature[x]", current: false));

        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = 120;

        var exception = Record.Exception(() => console.Write(tree));

        Assert.Null(exception);
        // A bracketed branch label must round-trip as literal text.
        Assert.Contains("[feature[x]]", writer.ToString());
    }
}

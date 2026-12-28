using Noah.Cli;
using Noah.Sdk.Json;

namespace Noah.Core.Tests;

public sealed class TuiActivityTests
{
    [Fact]
    public void AgentSpeakerLabel_UsesProductName()
    {
        Assert.Equal("Noah", TuiApp.AgentSpeakerLabel);
    }

    [Theory]
    [InlineData("al_project", "{}", "Inspecting the Business Central project")]
    [InlineData("al_downloadsymbols", "{}", "Downloading Business Central symbols")]
    [InlineData("al_build", "{}", "Compiling the Business Central extension")]
    [InlineData("al_audit", "{}", "Verifying implementation evidence")]
    [InlineData("al_bug", "{\"title\":\"Posting date is not validated\"}", "Documenting a confirmed bug · Posting date is not validated")]
    [InlineData("microsoft_docs_search", "{\"query\":\"Record.Validate\"}", "Researching Microsoft Learn · Record.Validate")]
    [InlineData("al_symbolsearch", "{\"objectName\":\"Sales Header\"}", "Reading Business Central symbols · Sales Header · dependencies")]
    [InlineData("al_symbolsearch", "{\"query\":\"Release Sales Document\",\"scope\":\"project\",\"kinds\":[\"Codeunit\"]}", "Reading Business Central symbols · Release Sales Document · project · Codeunit")]
    [InlineData("fs_read", "{\"path\":\"src/codeunits/Posting.al\"}", "Reading source · Posting.al")]
    [InlineData("fs_edit", "{\"path\":\"src/Program.cs\"}", "Editing a project file · Program.cs")]
    [InlineData("vscode_review", "{\"path\":\"src/codeunits/Posting.al\"}", "Reviewing proposed AL code · Posting.al")]
    public void ToolActivity_UsesUserFacingLanguage(string tool, string arguments, string expected)
    {
        var activity = TuiActivity.ForTool(tool, NoahJson.Parse(arguments));

        Assert.Equal(expected, activity.Display);
    }

    [Theory]
    [InlineData("initialize", "Synchronizing the repository and starting the workflow")]
    [InlineData("draft", "Drafting the extension specification")]
    [InlineData("plan", "Creating the implementation plan")]
    [InlineData("start", "Starting implementation · task 2")]
    public void WorkflowActivity_ExplainsTheCurrentStage(string action, string expected)
    {
        var activity = TuiActivity.ForTool(
            "al_workflow",
            NoahJson.Parse($$"""{"action":"{{action}}","taskNumber":2}"""));

        Assert.Equal(expected, activity.Display);
    }

    [Fact]
    public void SymbolSearchResult_SummarizesCountScopeAndTruncation()
    {
        var summary = TuiActivity.SymbolSearchResult(
            """{"symbols":[],"review":{"resultCount":20,"scope":"dependencies","truncated":true}}""");

        Assert.Equal("20 symbols · dependencies · truncated", summary);
    }

    [Theory]
    [InlineData("clarifying", null, "Analyzing requirements for the specification")]
    [InlineData("confirmed", null, "Planning the implementation")]
    [InlineData("implementing", "Create posting subscriber", "Implementing · Create posting subscriber")]
    [InlineData(null, null, "Analyzing the Business Central project")]
    public void ThinkingActivity_ReflectsWorkflowPhase(
        string? phase,
        string? task,
        string expected)
    {
        Assert.Equal(expected, TuiApp.BusinessCentralThinkingActivity(phase, task));
    }

    [Fact]
    public void AgentActivityBar_IsFixedWidthAndMovesBetweenFrames()
    {
        var first = TuiApp.ActivityBar(frame: 0);
        var next = TuiApp.ActivityBar(frame: 3);

        Assert.Equal(12, TextLayout.VisibleWidth(first));
        Assert.Equal(12, TextLayout.VisibleWidth(next));
        Assert.NotEqual(first, next);
        Assert.Contains("██", first);
        Assert.Contains("██", next);
    }
}

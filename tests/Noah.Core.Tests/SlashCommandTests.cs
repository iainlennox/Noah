using Noah.Cli;
using Noah.Extensions.BusinessCentral;

namespace Noah.Core.Tests;

public class SlashCommandTests
{
    [Fact]
    public void BusinessCentralOverview_ExplainsStagesCapabilitiesAndApprovalBoundary()
    {
        var overview = string.Join("\n", TuiApp.BusinessCentralOverviewLines());

        Assert.Contains("specification review", overview);
        Assert.Contains("implementation plan review", overview);
        Assert.Contains("app.json", overview);
        Assert.Contains("compile", overview);
        Assert.Contains("Publishing", overview);
    }

    [Fact]
    public void BusinessCentralMascot_ShowsLettersAndAnimatesWhileBusy()
    {
        var idle = TuiApp.MascotGlyphs(businessCentral: true, busy: false, frame: 0);
        var frames = Enumerable.Range(0, 8)
            .Select(frame => TuiApp.MascotGlyphs(businessCentral: true, busy: true, frame))
            .ToArray();

        Assert.Contains('B', idle.Top);
        Assert.Contains('C', idle.Top);
        Assert.Contains('⚙', idle.Top);
        Assert.Equal(7, TextLayout.VisibleWidth(idle.Top));
        Assert.Equal(7, TextLayout.VisibleWidth(idle.Face));
        Assert.All(frames, frame => Assert.Equal(7, TextLayout.VisibleWidth(frame.Top)));
        Assert.All(frames, frame => Assert.Equal(7, TextLayout.VisibleWidth(frame.Face)));
        Assert.Equal(8, frames.Select(frame => (frame.Top, frame.Face)).Distinct().Count());
        Assert.Contains(frames, frame => frame.Face.Contains("BC", StringComparison.Ordinal));
        Assert.Contains(frames, frame => frame.Top.IndexOf("BC", StringComparison.Ordinal) == 1);
        Assert.Contains(frames, frame => frame.Top.IndexOf("BC", StringComparison.Ordinal) == 4);
        Assert.True(frames.Select(frame => frame.Top[0]).Distinct().Count() > 1);
    }

    [Fact]
    public void GeneralMascot_ShowsDeadpanFaceAndAnimatesWhileBusy()
    {
        var idle = TuiApp.MascotGlyphs(businessCentral: false, busy: false, frame: 0);
        var busy = TuiApp.MascotGlyphs(businessCentral: false, busy: true, frame: 0);

        Assert.Equal(5, TextLayout.VisibleWidth(idle.Top));
        Assert.Equal(5, TextLayout.VisibleWidth(idle.Face));
        Assert.Contains('¬', idle.Face);
        Assert.Equal(5, TextLayout.VisibleWidth(busy.Top));
        Assert.Equal(5, TextLayout.VisibleWidth(busy.Face));
    }

    [Fact]
    public void BusinessCentralProcessDiagram_ShowsEveryWorkflowStageInOrder()
    {
        var diagram = string.Join("\n", TuiApp.BusinessCentralProcessDiagramLines());

        var discover = diagram.IndexOf("Discover & clarify", StringComparison.Ordinal);
        var specify = diagram.IndexOf("Specify & approve", StringComparison.Ordinal);
        var plan = diagram.IndexOf("Plan & approve", StringComparison.Ordinal);
        var implement = diagram.IndexOf("Implement in order", StringComparison.Ordinal);
        var verify = diagram.IndexOf("Build & verify", StringComparison.Ordinal);
        Assert.True(discover < specify && specify < plan && plan < implement && implement < verify);
        Assert.Equal(4, diagram.Count(character => character == '↓'));
    }

    [Fact]
    public void BusinessCentralPrompt_LeavesTaskGuidanceToBundledSkills()
    {
        Assert.Contains("business-central-al", BusinessCentralPrompt.Default);
        Assert.Contains("source and evidence boundary", BusinessCentralPrompt.Default);
        Assert.Contains("vscode_review", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("business-central-change", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("business-central-debug", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("business-central-inspect", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("business-central-upgrade", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("al_build", BusinessCentralPrompt.Default);
        Assert.DoesNotContain("al_audit", BusinessCentralPrompt.Default);
    }

    [Fact]
    public void Match_EmptyPrefix_ReturnsEveryCommand()
    {
        Assert.Equal(SlashCommands.All.Count, SlashCommands.Match(string.Empty).Count);
    }

    [Fact]
    public void Match_FiltersByPrefixCaseInsensitively()
    {
        var matches = SlashCommands.Match("EX");

        Assert.Equal(new[] { "export", "exit" }, matches.Select(m => m.Name));
    }

    [Fact]
    public void Match_NoMatches_ReturnsEmpty()
    {
        Assert.Empty(SlashCommands.Match("zzz"));
    }

    [Theory]
    [InlineData("help")]
    [InlineData("YOLO")]
    [InlineData("businesscentral")]
    [InlineData("new")]
    [InlineData("sync")]
    public void IsExact_RecognizesCommandNames(string name)
    {
        Assert.True(SlashCommands.IsExact(name));
    }

    [Fact]
    public void IsExact_RejectsPartialNames()
    {
        Assert.False(SlashCommands.IsExact("hel"));
    }

    [Fact]
    public void Closest_SuggestsNearestCommand()
    {
        Assert.Equal("model", SlashCommands.Closest("modl"));
    }

    [Fact]
    public void Closest_ReturnsNullWhenNothingIsClose()
    {
        Assert.Null(SlashCommands.Closest("qqqqqqqq"));
    }

    [Fact]
    public void All_NamesAreUnique()
    {
        var names = SlashCommands.All.Select(c => c.Name).ToArray();
        Assert.Equal(names.Length, names.Distinct().Count());
    }

    [Fact]
    public void ToolResultReferences_ExtractsPathsAndUrlsFromJson()
    {
        var references = TuiApp.ToolResultReferences(
            """{"project":"/work/demo","manifestPath":"/work/demo/app.json","name":"demo","docsUrl":"https://learn.microsoft.com/test"}""");

        Assert.Equal(
            new[] { "/work/demo", "/work/demo/app.json", "https://learn.microsoft.com/test" },
            references);
    }

    [Fact]
    public void ToolResultReferences_IgnoresOrdinaryJsonValues()
    {
        var references = TuiApp.ToolResultReferences(
            """{"count":3,"name":"demo","description":"ordinary tool output"}""");

        Assert.Empty(references);
    }

    [Fact]
    public void ToolResultReferences_ExtractsReferencesFromPlainText()
    {
        var references = TuiApp.ToolResultReferences(
            "See https://example.com/docs and /work/demo/app.json for details.");

        Assert.Equal(new[] { "https://example.com/docs", "/work/demo/app.json" }, references);
    }

    [Fact]
    public void ToolResultReferences_ExtractsUrlEmbeddedInJsonText()
    {
        var references = TuiApp.ToolResultReferences(
            """{"stdout":"Documentation: https://example.com/docs"}""");

        Assert.Equal(new[] { "https://example.com/docs" }, references);
    }

    [Fact]
    public void ToolResultReferences_IgnoreRelativePathsAndClosingTags()
        => Assert.Equal(["/work/a.log"], TuiApp.ToolResultReferences("src/Web/Home.cs\n3: </div>\n./run.sh wrote /work/a.log"));
}

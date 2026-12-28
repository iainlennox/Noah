using System.Text;
using Noah.Cli;
using Noah.Extensions.Builtin.Tasks;

namespace Noah.Core.Tests;

public sealed class TaskFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"noah-taskfile-{Guid.NewGuid():N}.md");

    public void Dispose() => File.Delete(_path);

    private const string Spec = """
        # Spec
        ### Phase 1
        - [x] **1.1** Create the solution and `.gitignore`. Add one
          simple passing test.
        - [ ] **1.2** Add Identity.

        Done when:
        - [ ] Visiting `/` redirects.
        - [ ] 3 tests pass.

        ```markdown
        - [ ] **9.9** An example, not a task.
        ```
        - [ ] **2.1** Add properties.
          - [ ] with paging
        """;

    [Fact]
    public void Parse_UsesOnlyNumberedBoxesWhenThereAreAny()
    {
        var items = TaskFile.Parse(Spec);

        Assert.Equal(["1.1", "1.2", "2.1"], items.Select(item => item.Id));
        Assert.Equal([true, false, false], items.Select(item => item.Done));
        Assert.Equal("Create the solution and .gitignore", items[0].Title);
        Assert.Equal("Create the solution and `.gitignore`. Add one simple passing test.", items[0].Text);
        Assert.Contains("- [ ] with paging", items[2].Text);
        Assert.Equal(5, items[1].Line);
    }

    [Theory]
    [InlineData("- [ ] 1. First\n- [ ] 2) Second", "1,2")]
    [InlineData("* [ ] Task 1.1: First\n* [ ] **Task 1.2:** Second", "1.1,1.2")]
    [InlineData("- [ ] First\n- [ ] Second", "1,2")]
    [InlineData("- [ ] 1. First\n## Next\n- [ ] 1. Other", "1,2")]
    [InlineData("- plain\n1. text", "")]
    public void Parse_HandlesCommonNumbering(string markdown, string ids)
        => Assert.Equal(ids, string.Join(',', TaskFile.Parse(markdown).Select(item => item.Id)));

    [Fact]
    public void Parse_KeepsIdenticalUnnumberedTasksApart()
        => Assert.Equal(2, TaskFile.Parse("- [ ] Add tests\n- [ ] Add tests").Select(item => item.Key).Distinct().Count());

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public void SetDone_ChangesOneCharacterOnly(string newline, bool bom)
    {
        var encoding = new UTF8Encoding(bom);
        File.WriteAllText(_path, Spec.ReplaceLineEndings(newline), encoding);
        var before = File.ReadAllBytes(_path);

        Assert.True(TaskFile.SetDone(_path, "1.2", true));

        var after = File.ReadAllBytes(_path);
        Assert.Equal(before.Length, after.Length);
        Assert.Equal(1, before.Zip(after).Count(pair => pair.First != pair.Second));
        Assert.True(TaskFile.Read(_path).Single(item => item.Id == "1.2").Done);
        Assert.False(TaskFile.SetDone(_path, "7.7", true));
        Assert.True(TaskFile.SetDone(_path, "1.2", false));
        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData("Docs/spec.md", "Docs/spec.md", false, false, null)]
    [InlineData("Docs/my spec.md --auto --check dotnet test --no-build", "Docs/my spec.md", true, false, "dotnet test --no-build")]
    [InlineData("--auto spec.md", "spec.md", true, false, null)]
    [InlineData("spec.md --commit --auto --check make", "spec.md", true, true, "make")]
    [InlineData("spec.md --auto --commit", "spec.md", true, true, null)]
    [InlineData("--commit spec.md --auto", "spec.md", true, true, null)]
    [InlineData("spec.md --check tool --commit", "spec.md", false, false, "tool --commit")]
    [InlineData("spec.md --check \"npm test\"", "spec.md", false, false, "npm test")]
    public void Arguments_AreParsed(string arg, string file, bool auto, bool commit, string? check)
        => Assert.Equal((file, auto, commit, check), TuiApp.ParseTaskArguments(arg));

    [Fact]
    public void Pane_ShowsLabelsAndKeepsTheCurrentTaskInView()
    {
        var tasks = Enumerable.Range(1, 30).Select(number => new TaskPaneItem(
            number, "Title", number < 20 ? "complete" : number == 20 ? "in_progress" : "pending", $"{number}.5")).ToArray();

        var rows = BottomInputArea.RenderTaskPane(tasks, width: 30, height: 12);

        Assert.Equal(12, rows.Count);
        Assert.Contains("19/30 complete", rows[1]);
        Assert.Contains(rows, row => row.Contains("\u25cf 20.5 Title"));
        Assert.Contains(rows, row => row.Contains("\u25cb 21.5 Title"));
    }
}

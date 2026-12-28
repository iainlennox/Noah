using Noah.Extensions.Builtin.Tasks;

namespace Noah.Core.Tests;

public sealed class TaskRulesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-taskrules-{Guid.NewGuid():N}");

    public TaskRulesTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("## 1. Rules for every task")]
    [InlineData("## Rules")]
    [InlineData("# Instructions:")]
    [InlineData("### 2.1 Working rules ###")]
    [InlineData("## 1. How to work from this spec")]
    [InlineData("## Guidelines for the agent")]
    public void Rules_AreFoundUnderHeadingsAboutTheWork(string heading)
        => Assert.Equal("- Keep it small.", TaskFile.ParseRules($"{heading}\n\n- Keep it small.\n\n# Next\n\nOther.\n"));

    [Theory]
    [InlineData("## 6. Business rules")]
    [InlineData("## Validation rules")]
    [InlineData("## Rules for passwords")]
    [InlineData("## Project")]
    public void Rules_IgnoreHeadingsAboutTheProduct(string heading)
        => Assert.Empty(TaskFile.ParseRules($"{heading}\n\n- Rent is due monthly.\n"));

    [Fact]
    public void Rules_KeepSubsectionsAndCodeAndStopAtTheNextSection()
    {
        const string body = "Do this.\n\n```sh\n# Not a heading\n```\n\n### Rules\n\nAnd this.";
        Assert.Equal(body, TaskFile.ParseRules($"# Spec\r\n## Rules\r\n{body}\r\n## Pages\r\nHome.".Replace("\r\n", "\n")));
        Assert.Equal("One.\nTwo.", TaskFile.ParseRules("## Rules\r\n\r\nOne.\r\nTwo.\r\n"));
    }

    [Fact]
    public void Rules_LeaveOutASectionThatHoldsTheTasks()
        => Assert.Empty(TaskFile.ParseRules("# Instructions\n\n- [ ] 1. First\n- [ ] 2. Second\n"));

    [Fact]
    public void Rules_AreCutAtALineWhenVeryLong()
    {
        var rules = TaskFile.ParseRules("## Rules\n" + string.Concat(Enumerable.Repeat("- A rule to follow.\n", 500)));
        Assert.True(rules.Length < 4_100);
        Assert.EndsWith("- A rule to follow.\n(The rules continue in the file. Read the rest there.)", rules);
    }

    [Fact]
    public void Prompt_CarriesTheRulesForEveryTask()
    {
        File.WriteAllText(Path.Combine(_directory, "spec.md"),
            "## Rules\n- Do not open `tools/`.\n## Tasks\n- [ ] 1. First\n- [ ] 2. Second\n");
        var run = TaskRun.Create(_directory, "spec.md", null, auto: true);

        foreach (var task in run.Items)
        {
            var prompt = run.BuildPrompt(task);
            Assert.Contains($"{task.Text}\n\nRules from spec.md:\n- Do not open `tools/`.\n\n1. Follow the rules above.", prompt.ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public void Prompt_WithoutRulesTellsTheModelToLookForThem()
    {
        File.WriteAllText(Path.Combine(_directory, "spec.md"), "- [ ] 1. First\n");
        var run = TaskRun.Create(_directory, "spec.md", null, auto: true);

        var prompt = run.BuildPrompt(run.Next!);

        Assert.Contains("First\n\n1. Read spec.md and follow any rules in it", prompt.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Rules from", prompt);
    }
}

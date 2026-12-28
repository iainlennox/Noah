using System.Text.Json;
using Noah.Extensions.Builtin;
using Noah.Extensions.Builtin.Tasks;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public sealed class FailureHelpTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-failure-{Guid.NewGuid():N}");

    public FailureHelpTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("error CS0246: The type or namespace name 'JsonSerialiser' could not be found", "JsonSerializer in System.Text.Json")]
    [InlineData("error CS0246: The type or namespace name 'ConcurrentDictionary<,>' could not be found", "ConcurrentDictionary is in System.Collections.Concurrent")]
    [InlineData("error CS0246: The type or namespace name 'obsoleteAttribute' could not be found", "")]
    [InlineData("error CS0246: The type or namespace name 'ObsoLete' could not be found", "Obsolete in System")]
    [InlineData("error CS0103: The name 'Stopwatch' does not exist in the current context", "Stopwatch is in System.Diagnostics")]
    [InlineData("error CS1061: 'DateTime?' does not contain a definition for 'Date' and no accessible extension method 'Date'", "use .Value.Date")]
    public void CompilerErrors_GetTheExactName(string error, string expected)
        => Assert.Contains(expected, CSharpHints.For($"Web/A.cs(3,5): {error}"));

    [Theory]
    [InlineData("error CS0103: The name 'total' does not exist in the current context")]
    [InlineData("error CS0246: The type or namespace name 'EnquiryModel' could not be found")]
    [InlineData("error CS0103: The name 'Obsolete' does not exist in the current context")]
    [InlineData("error CS1002: ; expected")]
    [InlineData("The name 'Stopwatch' does not exist")]
    public void OtherErrors_GetNoHint(string output) => Assert.Equal(string.Empty, CSharpHints.For(output));

    [Fact]
    public void RepeatedErrors_GetOneHint()
    {
        var hints = CSharpHints.For("""
            A.cs(1,2): error CS0246: The type or namespace name 'stringbuilder' could not be found
            A.cs(1,2): error CS0246: The type or namespace name 'Stringbuilder' could not be found
            A.cs(9,2): error CS0246: The type or namespace name 'StringbuilderAttribute' could not be found
            """);
        Assert.Equal("[Noah: there is no Stringbuilder in .NET, but there is StringBuilder in System.Text. Correct the spelling.]", hints);
    }

    [Theory]
    [InlineData("Colour", "Color", true)]
    [InlineData("Color", "Colour", true)]
    [InlineData("Serialiser", "Serializer", true)]
    [InlineData("abc", "abcd", true)]
    [InlineData("abcd", "abdc", false)]
    [InlineData("abc", "abcde", false)]
    public void OneEditApart(string left, string right, bool expected)
        => Assert.Equal(expected, CSharpHints.IsOneEditApart(left, right));

    [Theory]
    [InlineData("exit 3 | tail -5", 3)]
    [InlineData("(echo 'a | b'; exit 3) 2>&1 | grep -E \"a|b\"", 3)]
    [InlineData("true; sh -c 'exit 3' | tail -5", 3)]
    [InlineData("echo x | tail -5", 0)]
    [InlineData("seq 1 100000 | head -1", 0)]
    [InlineData("seq 1 100000 | grep -m1 5 | cat", 0)]
    [InlineData("false | true; echo done", 0)]
    public async Task PipedCommands_ReportTheCommandThatFailed(string command, int expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var result = await new ShellExecTool().ExecuteAsync(
            new ToolContext { WorkingDirectory = _directory, Services = null!, UserInterface = null! },
            NoahJson.Parse(JsonSerializer.Serialize(new { command })), CancellationToken.None);
        Assert.StartsWith($"exit code {expected}", result.ToText());
        Assert.DoesNotContain("pipefail", result.ToText());

        Assert.Equal(expected == 0, (await TaskCheck.RunAsync(command, _directory, CancellationToken.None)).Passed);
    }

    private TaskRun Begin(string? check = null)
    {
        File.WriteAllText(Path.Combine(_directory, "spec.md"), "- [ ] 1. One\n- [ ] 2. Two\n");
        var run = TaskRun.Create(_directory, "spec.md", check, auto: false);
        run.Begin(run.Next!);
        return run;
    }

    private static async Task<string> After(TaskRun run, string text, string tool = "shell_exec")
        => (await run.NoteRepeatedFailureAsync(new ToolResultArgs(tool, text, false), CancellationToken.None)).ResultText[text.Length..];

    [Fact]
    public async Task AFailureThatComesBack_IsPointedOut()
    {
        var run = Begin();
        Assert.Empty(await After(run, "exit code 1\nA.cs(3,5): error CS1501: No overload\nTook 12.5s"));
        Assert.Empty(await After(run, "exit code 1\n/contact: should be 400, but returned 404"));
        Assert.Empty(await After(run, "exit code 1\n/contact: should be 400, but returned 500"));
        Assert.Contains("same failure as an earlier attempt", await After(run, "exit code 1\nA.cs(9,1): error CS1501: No overload\nTook 3s"));
        Assert.Contains("3 times", await After(run, "exit code 1\nA.cs(9,1): error CS1501: No overload\nTook 3s"));

        // Success, silence and other tools are not failures.
        for (var i = 0; i < 3; i++)
        {
            Assert.Empty(await After(run, "exit code 0\nfine"));
            Assert.Empty(await After(run, "exit code 1"));
            Assert.Empty(await After(run, "exit code 1\nx", "fs_read"));
        }

        run.Begin(run.Next!);
        Assert.Empty(await After(run, "exit code 1\nA.cs(3,5): error CS1501: No overload"));
    }

    [Fact]
    public async Task TheModelsOwnCheckAndNoahs_CountTogether()
    {
        if (OperatingSystem.IsWindows()) return;
        var run = Begin("echo broken; exit 1");
        Assert.Empty(await After(run, "exit code 1\nbroken"));
        Assert.Contains("same failure as an earlier attempt", (await run.CompleteAsync("Done.", CancellationToken.None)).Message);
    }
}

using System.Text.Json;
using Noah.Core.Di;
using Noah.Core.UI;
using Noah.Extensions.Builtin;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public sealed class BuiltinToolsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-tools-{Guid.NewGuid():N}");

    public BuiltinToolsTests()
    {
        foreach (var file in new[] { "top.cs", "src/a.cs", "src/a.md", "src/deep/b.cs", "src/deep/er/c.cs", "tests/t.cs", "odd{1}.txt" })
        {
            var path = Path.Combine(_directory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Task<ToolResult> RunAsync(ITool tool, object arguments)
        => tool.ExecuteAsync(
            new ToolContext { Services = new Container(), UserInterface = new NullUserInterface(), WorkingDirectory = _directory },
            JsonSerializer.SerializeToElement(arguments), CancellationToken.None);

    [Theory]
    [InlineData("*.cs", "top.cs")]
    [InlineData("src/*.cs", "src/a.cs")]
    [InlineData("./src/*.cs", "src/a.cs")]
    [InlineData("src/a.md", "src/a.md")]
    [InlineData("src/*/*.cs", "src/deep/b.cs")]
    [InlineData("src/?.cs", "src/a.cs")]
    [InlineData("**/*.cs", "src/a.cs src/deep/b.cs src/deep/er/c.cs tests/t.cs top.cs")]
    [InlineData("src/**/*.cs", "src/a.cs src/deep/b.cs src/deep/er/c.cs")]
    [InlineData("**/deep/*.cs", "src/deep/b.cs")]
    [InlineData("src/**", "src/a.cs src/a.md src/deep/b.cs src/deep/er/c.cs")]
    [InlineData("{src,tests}/*.cs", "src/a.cs tests/t.cs")]
    [InlineData("src/*.{cs,md}", "src/a.cs src/a.md")]
    [InlineData("src/*.txt", "")]
    public async Task Glob_MatchesTheWholePath(string pattern, string expected)
    {
        var text = (await RunAsync(new FsGlobTool(), new { pattern })).ToText();

        Assert.Equal(expected.Length == 0 ? "No files match." : expected.Replace(' ', '\n'), text);
    }

    [Fact]
    public async Task Glob_AcceptsAFullPathInsideTheBase()
    {
        var result = await RunAsync(new FsGlobTool(), new { pattern = Path.Combine(_directory, "src", "*.cs") });

        Assert.Single(result.ToText().Split('\n'));
    }

    [Theory]
    [InlineData("../*.cs", "cannot contain '..'")]
    [InlineData("src/../../*", "cannot contain '..'")]
    [InlineData("/etc/*", "outside")]
    [InlineData("missing/*.cs", "Directory not found")]
    public async Task Glob_ExplainsPatternsItCannotSearch(string pattern, string expected)
    {
        var result = await RunAsync(new FsGlobTool(), new { pattern });

        Assert.True(result.IsError);
        Assert.Contains(expected, result.Error);
    }

    [Theory]
    [InlineData("""echo "a \"quoted\" word" """, "a \"quoted\" word")]
    [InlineData("""printf '%s' 'x\"y'""", "x\\\"y")]
    [InlineData("""printf '%s' 'a\\b\'""", "a\\\\b\\")]
    [InlineData("""V=ok; printf '%s' "$V"; printf '%s' "`echo 1`" """, "ok1")]
    [InlineData("cat <<'EOF'\nContains(\"value=\\\"950\\\"\")\nEOF", "Contains(\"value=\\\"950\\\"\")")]
    public async Task Shell_ReceivesTheCommandUnchanged(string command, string expected)
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await RunAsync(new ShellExecTool(), new { command });

        Assert.Equal("exit code 0\n" + expected, result.ToText());
    }

    [Fact]
    public async Task Shell_KeepsOutputPrintedBeforeATimeout()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await RunAsync(new ShellExecTool(), new { command = "echo progress; echo trouble >&2; sleep 30", timeoutMs = 1_000 });

        Assert.True(result.IsError);
        Assert.Contains("Timed out after 1000ms", result.Error);
        Assert.Contains("progress", result.Error);
        Assert.Contains("trouble", result.Error);
    }

    private void AddFile(string path, string text)
    {
        var full = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public async Task Read_ReturnsOnlyTheLinesAskedFor()
    {
        AddFile("notes.txt", "one\r\ntwo\r\n\"three\"\r\nfour");

        Assert.Equal("notes.txt (4 lines)\none\ntwo\n\"three\"\nfour", (await RunAsync(new FsReadTool(), new { path = "notes.txt" })).ToText());
        Assert.Equal("notes.txt (lines 2-3 of 4)\ntwo\n\"three\"",
            (await RunAsync(new FsReadTool(), new { path = "notes.txt", startLine = 2, endLine = 3 })).ToText());
        Assert.Equal("notes.txt (lines 4-4 of 4)\nfour",
            (await RunAsync(new FsReadTool(), new { path = "notes.txt", startLine = 4, endLine = 99 })).ToText());
        Assert.Contains("has 4 lines", (await RunAsync(new FsReadTool(), new { path = "notes.txt", startLine = 5 })).Error);
        Assert.True((await RunAsync(new FsReadTool(), new { path = "notes.txt", startLine = 3, endLine = 2 })).IsError);
    }

    [Fact]
    public async Task Search_FindsLinesAndSkipsBuildOutput()
    {
        AddFile("web/web.csproj", "<Project />");
        AddFile("web/Home.cs", "class Home\n{\n    int Total;\n}\n");
        AddFile("web/Cart.cs", "a\nb\nTotal\nc\nd\ne\nTotal\n");
        AddFile("web/bin/Copy.cs", "Total");
        AddFile("web/obj/Copy.cs", "Total");
        AddFile("scripts/bin/run.sh", "Total");
        AddFile("node_modules/x/index.js", "Total");
        AddFile("web/logo.dat", "\0Total");

        Assert.Equal("scripts/bin/run.sh\n1: Total\n\nweb/Cart.cs\n3: Total\n7: Total\n\nweb/Home.cs\n3:     int Total;",
            (await RunAsync(new FsSearchTool(), new { pattern = "Total" })).ToText());
        Assert.Equal("web/Cart.cs\n2- b\n3: Total\n4- c\n--\n6- e\n7: Total\n8- ",
            (await RunAsync(new FsSearchTool(), new { pattern = "total", ignoreCase = true, path = "web", files = "Ca*.cs", context = 1 })).ToText() + " ");
        // Written the way grep expects, and not a valid expression at all.
        Assert.Contains("1: class Home", (await RunAsync(new FsSearchTool(), new { pattern = "nothing\\|class", path = "web/Home.cs" })).ToText());
        Assert.Equal("No matches.", (await RunAsync(new FsSearchTool(), new { pattern = "Total(" })).ToText());
        Assert.Contains("Total", (await RunAsync(new FsSearchTool(), new { pattern = "Total", path = "web/bin" })).ToText());
        Assert.True((await RunAsync(new FsSearchTool(), new { pattern = "x", path = "missing" })).IsError);
    }

    [Fact]
    public async Task Search_StopsBeforeFillingTheContext()
    {
        AddFile("many.txt", string.Join('\n', Enumerable.Repeat("hit " + new string('x', 3_000), 500)));

        var text = (await RunAsync(new FsSearchTool(), new { pattern = "hit" })).ToText();

        Assert.InRange(text.Length, 1_000, 9_000);
        Assert.Contains("Stopped early", text);
    }

    [Fact]
    public async Task Glob_SkipsBuildOutputUnlessNamed()
    {
        AddFile("app/app.csproj", "");
        AddFile("app/A.cs", "");
        AddFile("app/obj/B.cs", "");

        Assert.Equal("app/A.cs", (await RunAsync(new FsGlobTool(), new { pattern = "app/**/*.cs" })).ToText());
        Assert.Equal("app/obj/B.cs", (await RunAsync(new FsGlobTool(), new { pattern = "**/obj/*.cs" })).ToText());
    }

    [Fact]
    public void DotnetOutput_KeepsWhatFailedAndDropsTheRest()
    {
        const string output = """
              Determining projects to restore...
              All projects are up-to-date for restore.
            /work/Web/Web.csproj : warning NU1903: Package 'X' 1.0 has a known high severity vulnerability, https://a/1 [/work/App.slnx]
            /work/Tests/Tests.csproj : warning NU1903: Package 'X' 1.0 has a known high severity vulnerability, https://a/1
            /work/Web/Home.cs(3,5): error CS0103: The name 'x' does not exist [/work/Web/Web.csproj]
              Web -> /work/Web/bin/Debug/net10.0/Web.dll
            [xUnit.net 00:00:03.21]     Tests.Home.Loads [FAIL]
            [xUnit.net 00:00:03.99]     Tests.Home.NotReported [FAIL]
              Failed Tests.Home.Loads [937 ms]
              Error Message:
               Expected: 1
              Stack Trace:
                 at System.Net.Http.HttpResponseMessage.EnsureSuccessStatusCode()
               at System.Net.Http.HttpClient.GetStringAsyncCore()
               at Tests.Home.Loads() in /work/Tests/Home.cs:line 34
            --- End of stack trace from previous location ---
            /work/Web/Home.cs(3,5): error CS0103: The name 'x' does not exist [/work/Web/Web.csproj]

            Failed!  - Failed:     2, Passed:    40
            """;

        Assert.Equal("""
            Web/Web.csproj : warning NU1903: Package 'X' 1.0 has a known high severity vulnerability, https://a/1
            Web/Home.cs(3,5): error CS0103: The name 'x' does not exist
            [xUnit.net 00:00:03.99]     Tests.Home.NotReported [FAIL]
              Failed Tests.Home.Loads [937 ms]
              Error Message:
               Expected: 1
              Stack Trace:
                 at System.Net.Http.HttpResponseMessage.EnsureSuccessStatusCode()
               at Tests.Home.Loads() in Tests/Home.cs:line 34

            Failed!  - Failed:     2, Passed:    40
            """.ReplaceLineEndings("\n"), CommandOutput.Shorten(output, "cd /work && dotnet test 2>&1", "/work"));

        Assert.Equal("warn : NU1902: Package 'X' is bad\ninfo : PackageReference for package 'Y' added", CommandOutput.Shorten(
            "info : Adding PackageReference\nwarn : NU1902: Package 'X' is bad\ninfo : PackageReference for package 'Y' added\nwarn : NU1902: Package 'X' is bad",
            "dotnet add package Y", "/work"));

        // Other commands may be showing a file, so their lines are left alone.
        Assert.Equal(output.ReplaceLineEndings("\n"), CommandOutput.Shorten(output, "cat log.txt", "/work"));
        Assert.Equal("ok " + new string('x', 1_997) + " [... 3 more characters on this line]",
            CommandOutput.Shorten("\u001b[32mok\u001b[0m " + new string('x', 2_000), "cat a", "/work"));
    }
}

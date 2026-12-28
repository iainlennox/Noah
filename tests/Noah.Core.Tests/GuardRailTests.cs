using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Core.Guards;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class GuardRailTests : IDisposable
{
    private readonly string _cwd;

    public GuardRailTests()
    {
        _cwd = Path.Combine(Path.GetTempPath(), $"irl-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_cwd);
    }

    public void Dispose()
    {
        try { Directory.Delete(_cwd, recursive: true); } catch { }
    }

    private static ToolCallArgs Args(string tool, string argumentsJson)
        => new(tool, JsonDocument.Parse(argumentsJson).RootElement.Clone(), null!);

    private static ToolCallArgs Args(string tool, JsonObject arguments)
        => new(tool, JsonDocument.Parse(arguments.ToJsonString()).RootElement.Clone(), null!);

    private static string ArgAt(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var el) &&
           el.ValueKind == JsonValueKind.String ? el.GetString()! : "";

    private GuardRail Guard(bool enabled) => new(_cwd) { Enabled = enabled };

    [Fact]
    public async Task Disabled_PassesEverythingThrough()
    {
        var guard = Guard(enabled: false);
        var args = Args("shell_exec", """{"command":"Remove-Item . -Recurse -Force"}""");
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("shell_exec", result.ToolName);
    }

    [Fact]
    public async Task Confinement_BlocksFileOutsideBoundaryWhenGeneralGuardsAreDisabled()
    {
        var guard = Guard(enabled: false);
        guard.ConfineFileAccessTo(_cwd);
        var outside = Path.Combine(Path.GetDirectoryName(_cwd)!, "neighbor", "Example.al");

        var result = await guard.EvaluateAsync(
            Args("fs_read", new JsonObject { ["path"] = outside }), CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("outside the allowed directory", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Confinement_BlocksParentTraversalInShellCommand()
    {
        var guard = Guard(enabled: false);
        guard.ConfineFileAccessTo(_cwd);

        var result = await guard.EvaluateAsync(
            Args("shell_exec", """{"command":"rg pattern ../neighbor"}"""), CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("parent-directory traversal", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Confinement_BlocksAbsoluteOutsidePathInShellCommand()
    {
        var guard = Guard(enabled: false);
        guard.ConfineFileAccessTo(_cwd);
        var outside = Path.Combine(Path.GetDirectoryName(_cwd)!, "neighbor", "Example.al");

        var result = await guard.EvaluateAsync(
            Args("shell_exec", new JsonObject { ["command"] = $"rg pattern {outside}" }), CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("outside the Business Central repository boundary", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Enabled_BlocksDestructiveShellVerb()
    {
        var guard = Guard(enabled: true);
        var args = Args("shell_exec", """{"command":"del important.txt"}""");
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("destructive", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Enabled_AllowsPlainCommandInsideDirectory()
    {
        var guard = Guard(enabled: true);
        var args = Args("shell_exec", """{"command":"dotnet build"}""");
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("shell_exec", result.ToolName);
    }

    [Fact]
    public async Task Enabled_BlocksShellCwdOutsideDirectory()
    {
        var guard = Guard(enabled: true);
        var outside = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var args = Args("shell_exec", new JsonObject { ["command"] = "dir", ["cwd"] = outside });
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("outside", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Enabled_AllowsCwdInsideDirectory()
    {
        var guard = Guard(enabled: true);
        var target = Path.Combine(_cwd, "sub");
        var args = Args("shell_exec", new JsonObject { ["command"] = "dotnet new console", ["cwd"] = target });
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("shell_exec", result.ToolName);
    }

    [Fact]
    public async Task Enabled_BlocksPathEscapingDirectory()
    {
        var guard = Guard(enabled: true);
        var outside = Path.Combine(Path.GetTempPath(), "outside.txt");
        var args = Args("fs_read", new JsonObject { ["path"] = outside });
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("outside the session directory", ArgAt(result.Arguments, "reason"));
    }

    [Fact]
    public async Task Enabled_AllowsRelativePathInsideDirectory()
    {
        var guard = Guard(enabled: true);
        var args = Args("fs_read", """{"path":"Sketches/Program.cs"}""");
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("fs_read", result.ToolName);
    }

    [Fact]
    public async Task Enabled_BlocksVsCodeReviewOutsideDirectory()
    {
        var guard = Guard(enabled: true);
        var outside = Path.Combine(Path.GetTempPath(), "review-outside.txt");
        var args = Args("vscode_review", new JsonObject { ["path"] = outside, ["content"] = "change" });
        var result = await guard.EvaluateAsync(args, CancellationToken.None);
        Assert.Equal("guard_blocked", result.ToolName);
    }

    [Fact]
    public async Task GuardBlockedTool_ReturnsErrorResult()
    {
        var tool = new GuardBlockedTool();
        var context = new ToolContext
        {
            Services = null!,
            UserInterface = new Noah.Core.UI.NullUserInterface(),
            WorkingDirectory = _cwd,
        };
        var result = await tool.ExecuteAsync(context, NoahJson.Parse("""{"reason":"no deletes"}"""), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("no deletes", result.ToText());
    }
}

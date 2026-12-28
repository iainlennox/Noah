using System.Text.Json;
using Noah.Core.UI;
using Noah.Extensions.Builtin;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

public sealed class VsCodeReviewToolTests : IDisposable
{
    private readonly string _cwd = Path.Combine(Path.GetTempPath(), $"irl-vscode-test-{Guid.NewGuid():N}");

    public VsCodeReviewToolTests() => Directory.CreateDirectory(_cwd);

    public void Dispose()
    {
        try { Directory.Delete(_cwd, recursive: true); } catch { }
    }

    [Fact]
    public async Task AppliesReviewedRightHandContentAfterConfirmation()
    {
        var target = Path.Combine(_cwd, "Program.cs");
        await File.WriteAllTextAsync(target, "before");
        var ui = new ReviewUi(confirm: true);
        var tool = new VsCodeReviewTool(async (startInfo, ct) =>
        {
            Assert.Equal("code", startInfo.FileName);
            Assert.Contains("--reuse-window", startInfo.ArgumentList);
            Assert.Contains("--diff", startInfo.ArgumentList);
            Assert.Equal("--wait", startInfo.ArgumentList[^1]);
            await File.WriteAllTextAsync(startInfo.ArgumentList[3], "reviewed in vscode", ct);
            return new VsCodeReviewTool.EditorLaunchResult(0, string.Empty);
        });

        var result = await tool.ExecuteAsync(Context(ui), Args("Program.cs", "proposed"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":true", result.ToText());
        Assert.Equal("reviewed in vscode", await File.ReadAllTextAsync(target));
        Assert.Contains("Program.cs", ui.Confirmation!);
    }

    [Fact]
    public async Task EditorAcceptAppliesWithoutTerminalConfirmation()
    {
        var target = Path.Combine(_cwd, "accepted.cs");
        await File.WriteAllTextAsync(target, "before");
        var ui = new ReviewUi(confirm: false);
        var tool = new VsCodeReviewTool(async (startInfo, ct) =>
        {
            var reviewDirectory = Path.GetDirectoryName(startInfo.ArgumentList[3])!;
            await File.WriteAllTextAsync(startInfo.ArgumentList[3], "accepted edit", ct);
            await File.WriteAllTextAsync(Path.Combine(reviewDirectory, ".irl-decision"), "accept", ct);
            return new VsCodeReviewTool.EditorLaunchResult(0, string.Empty);
        });

        var result = await tool.ExecuteAsync(Context(ui), Args("accepted.cs", "proposal"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":true", result.ToText());
        Assert.Equal("accepted edit", await File.ReadAllTextAsync(target));
        Assert.Null(ui.Confirmation);
    }

    [Fact]
    public async Task EditorRejectLeavesFileUntouchedWithoutTerminalConfirmation()
    {
        var target = Path.Combine(_cwd, "rejected.cs");
        await File.WriteAllTextAsync(target, "original");
        var ui = new ReviewUi(confirm: true);
        var tool = new VsCodeReviewTool(async (startInfo, ct) =>
        {
            var reviewDirectory = Path.GetDirectoryName(startInfo.ArgumentList[3])!;
            await File.WriteAllTextAsync(Path.Combine(reviewDirectory, ".irl-decision"), "reject", ct);
            return new VsCodeReviewTool.EditorLaunchResult(0, string.Empty);
        });

        var result = await tool.ExecuteAsync(Context(ui), Args("rejected.cs", "proposal"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":false", result.ToText());
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Null(ui.Confirmation);
    }

    [Fact]
    public async Task FailedEditorLaunch_CanApplyAfterExplicitTerminalConfirmation()
    {
        var target = Path.Combine(_cwd, "fallback.cs");
        await File.WriteAllTextAsync(target, "before");
        var ui = new ReviewUi(confirm: true);
        var tool = new VsCodeReviewTool((_, _) =>
            Task.FromResult(new VsCodeReviewTool.EditorLaunchResult(1, "bridge unavailable")));

        var result = await tool.ExecuteAsync(Context(ui), Args("fallback.cs", "proposed"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":true", result.ToText());
        Assert.Contains("\"editorReviewAvailable\":false", result.ToText());
        Assert.Equal("proposed", await File.ReadAllTextAsync(target));
        Assert.Contains("without an editor diff", ui.Confirmation!);
    }

    [Fact]
    public async Task FailedEditorLaunch_RejectionLeavesFileUntouched()
    {
        var target = Path.Combine(_cwd, "fallback-rejected.cs");
        await File.WriteAllTextAsync(target, "before");
        var ui = new ReviewUi(confirm: false);
        var tool = new VsCodeReviewTool((_, _) =>
            Task.FromResult(new VsCodeReviewTool.EditorLaunchResult(1, "bridge unavailable")));

        var result = await tool.ExecuteAsync(
            Context(ui), Args("fallback-rejected.cs", "proposed"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":false", result.ToText());
        Assert.Equal("before", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task RejectionLeavesExistingFileUntouched()
    {
        var target = Path.Combine(_cwd, "notes.txt");
        await File.WriteAllTextAsync(target, "keep me");
        var tool = new VsCodeReviewTool((_, _) =>
            Task.FromResult(new VsCodeReviewTool.EditorLaunchResult(0, string.Empty)));

        var result = await tool.ExecuteAsync(Context(new ReviewUi(confirm: false)), Args("notes.txt", "replace me"), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains("\"applied\":false", result.ToText());
        Assert.Equal("keep me", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task HeadlessUiCannotAutoApproveReview()
    {
        var launched = false;
        var tool = new VsCodeReviewTool((_, _) =>
        {
            launched = true;
            return Task.FromResult(new VsCodeReviewTool.EditorLaunchResult(0, string.Empty));
        });

        var result = await tool.ExecuteAsync(Context(new NullUserInterface()), Args("file.txt", "content"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("interactive TUI", result.Error);
        Assert.False(launched);
        Assert.False(File.Exists(Path.Combine(_cwd, "file.txt")));
    }

    [Fact]
    public async Task RejectsTargetOutsideWorkingDirectoryEvenWithoutGuards()
    {
        var tool = new VsCodeReviewTool((_, _) =>
            throw new InvalidOperationException("Editor must not launch."));
        var outside = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.txt");

        var result = await tool.ExecuteAsync(Context(new ReviewUi(confirm: true)), Args(outside, "content"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("inside the working directory", result.Error);
        Assert.False(File.Exists(outside));
    }

    private ToolContext Context(IUserInterface ui) => new()
    {
        Services = null!,
        UserInterface = ui,
        WorkingDirectory = _cwd,
    };

    private static JsonElement Args(string path, string content)
        => NoahJson.Parse(JsonSerializer.Serialize(new { path, content }));

    private sealed class ReviewUi(bool confirm) : IUserInterface
    {
        public bool IsInteractive => true;
        public string? Confirmation { get; private set; }

        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default)
        {
            Confirmation = message;
            return Task.FromResult(confirm);
        }

        public Task<string> InputAsync(string prompt, string? defaultValue = null, CancellationToken ct = default)
            => Task.FromResult(defaultValue ?? string.Empty);

        public Task<T> SelectAsync<T>(string prompt, IReadOnlyList<T> options, CancellationToken ct = default) where T : notnull
            => Task.FromResult(options[0]);

        public Task NotifyAsync(string message, CancellationToken ct = default) => Task.CompletedTask;

        public Task<string?> EditAsync(string initialContent = "", CancellationToken ct = default)
            => Task.FromResult<string?>(initialContent);
    }
}

using Noah.Cli;

namespace Noah.Core.Tests;

public sealed class VsCodeBridgeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"irl-bridge-test-{Guid.NewGuid():N}");

    public VsCodeBridgeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }


    [Fact]
    public async Task DoesNotCreateHandshakeWhenVsCodeIsNotRunning()
    {
        var bridge = new VsCodeBridge(
            () => false,
            _directory,
            TimeSpan.FromMilliseconds(10));

        var result = await bridge.ConnectAsync(CancellationToken.None);

        Assert.Equal(VsCodeConnectionState.NotRunning, result.State);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task ReportsConnectedOnlyAfterExtensionAcknowledgesToken()
    {
        var bridge = new VsCodeBridge(
            () => true,
            _directory,
            TimeSpan.FromMilliseconds(100));

        var extension = Task.Run(async () =>
        {
            string? request;
            do
            {
                request = Directory.EnumerateFiles(_directory, "*.request").SingleOrDefault();
                if (request is null) await Task.Delay(5);
            } while (request is null);

            var token = Path.GetFileNameWithoutExtension(request);
            await File.WriteAllTextAsync(Path.Combine(_directory, $"{token}.connected"), "connected");
        });

        var result = await bridge.ConnectAsync(CancellationToken.None);
        await extension;

        Assert.Equal(VsCodeConnectionState.Connected, result.State);
        Assert.Contains("connected", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task RunningEditorWithoutExtensionAcknowledgementUsesFallback()
    {
        var bridge = new VsCodeBridge(
            () => true,
            _directory,
            TimeSpan.FromMilliseconds(10));

        var result = await bridge.ConnectAsync(CancellationToken.None);

        Assert.Equal(VsCodeConnectionState.ExtensionUnavailable, result.State);
        Assert.Contains("did not respond", result.Message);
    }

    [Fact]
    public async Task LaunchAndConnectReturnsNotRunningWhenLauncherFails()
    {
        var bridge = new VsCodeBridge(
            () => false,
            _ => false,
            _directory,
            TimeSpan.FromMilliseconds(10));

        var result = await bridge.LaunchAndConnectAsync("/test/dir", CancellationToken.None);

        Assert.Equal(VsCodeConnectionState.NotRunning, result.State);
        Assert.Contains("Failed to launch VS Code", result.Message);
    }

    [Fact]
    public async Task LaunchAndConnectReturnsNotRunningWhenProcessDoesNotAppear()
    {
        var bridge = new VsCodeBridge(
            () => false,
            _ => true,
            _directory,
            TimeSpan.FromMilliseconds(20));

        var result = await bridge.LaunchAndConnectAsync("/test/dir", CancellationToken.None);

        Assert.Equal(VsCodeConnectionState.NotRunning, result.State);
        Assert.Contains("not detected after launch", result.Message);
    }

    [Fact]
    public async Task LaunchAndConnectReturnsConnectedWhenHandshakeAcknowledged()
    {
        var bridge = new VsCodeBridge(
            () => true,
            _ => true,
            _directory,
            TimeSpan.FromMilliseconds(100));

        var extension = Task.Run(async () =>
        {
            string? request;
            do
            {
                request = Directory.EnumerateFiles(_directory, "*.request").SingleOrDefault();
                if (request is null) await Task.Delay(5);
            } while (request is null);

            var token = Path.GetFileNameWithoutExtension(request);
            await File.WriteAllTextAsync(Path.Combine(_directory, $"{token}.connected"), "connected");
        });

        var result = await bridge.LaunchAndConnectAsync("/test/dir", CancellationToken.None);
        await extension;

        Assert.Equal(VsCodeConnectionState.Connected, result.State);
        Assert.Contains("connected", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task LaunchAndConnectReturnsExtensionUnavailableWhenNoHandshake()
    {
        var bridge = new VsCodeBridge(
            () => true,
            _ => true,
            _directory,
            TimeSpan.FromMilliseconds(10));

        var result = await bridge.LaunchAndConnectAsync("/test/dir", CancellationToken.None);

        Assert.Equal(VsCodeConnectionState.ExtensionUnavailable, result.State);
        Assert.Contains("did not respond", result.Message);
    }

    [Fact]
    public void IsRunningReflectsDelegate()
    {
        var running = false;
        var bridge = new VsCodeBridge(() => running, _directory, TimeSpan.FromMilliseconds(10));
        Assert.False(bridge.IsRunning);

        running = true;
        Assert.True(bridge.IsRunning);
    }

    [Fact]
    public async Task LaunchAndConnectUsesDedicatedLaunchTimeout()
    {
        var isRunning = false;
        var bridge = new VsCodeBridge(
            () => isRunning,
            (_, _) => { isRunning = true; return true; },
            _directory,
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(50));

        var result = await bridge.LaunchAndConnectAsync("/test/dir", CancellationToken.None);
        Assert.Equal(VsCodeConnectionState.ExtensionUnavailable, result.State);
    }

    [Fact]
    public async Task PollChangeSignals_ReturnsMatchingSignalsAndDeletesFiles()
    {
        var bridge = new VsCodeBridge(() => true, _directory, TimeSpan.FromMilliseconds(10));
        var targetWorkspace = Path.Combine(_directory, "work");

        var signal1 = Path.Combine(_directory, "signal-1.json");
        await File.WriteAllTextAsync(signal1, $$"""
        {
            "token": "token1",
            "type": "workspace_changes",
            "workspace": "{{targetWorkspace.Replace("\\", "/")}}",
            "activeFile": "src/codeunits/Posting.al",
            "timestamp": "2026-09-19T00:00:00Z"
        }
        """);

        var signal2 = Path.Combine(_directory, "signal-2.json");
        await File.WriteAllTextAsync(signal2, """
        {
            "token": "token2",
            "type": "workspace_changes",
            "workspace": null,
            "activeFile": "app.json",
            "timestamp": "2026-09-19T00:01:00Z"
        }
        """);

        var signals = bridge.PollChangeSignals(targetWorkspace);

        Assert.Equal(2, signals.Count);
        Assert.Equal("src/codeunits/Posting.al", signals[0].ActiveFile);
        Assert.Equal("app.json", signals[1].ActiveFile);
        Assert.False(File.Exists(signal1));
        Assert.False(File.Exists(signal2));
    }

    [Fact]
    public async Task PollChangeSignals_IgnoresSignalsForOtherWorkspaces()
    {
        var bridge = new VsCodeBridge(() => true, _directory, TimeSpan.FromMilliseconds(10));
        var targetWorkspace = Path.Combine(_directory, "work");
        var otherWorkspace = Path.Combine(_directory, "other");

        var signalOther = Path.Combine(_directory, "signal-other.json");
        await File.WriteAllTextAsync(signalOther, $$"""
        {
            "token": "token3",
            "type": "workspace_changes",
            "workspace": "{{otherWorkspace.Replace("\\", "/")}}",
            "activeFile": "Other.al",
            "timestamp": "2026-09-19T00:00:00Z"
        }
        """);

        var signals = bridge.PollChangeSignals(targetWorkspace);

        Assert.Empty(signals);
        Assert.True(File.Exists(signalOther));
    }

    [Fact]
    public async Task PollChangeSignals_CleansUpCorruptFiles()
    {
        var bridge = new VsCodeBridge(() => true, _directory, TimeSpan.FromMilliseconds(10));
        var corrupt = Path.Combine(_directory, "signal-corrupt.json");
        await File.WriteAllTextAsync(corrupt, "{ this is not valid json }");

        var signals = bridge.PollChangeSignals(_directory);

        Assert.Empty(signals);
        Assert.False(File.Exists(corrupt));
    }

    [Fact]
    public void GenerateSyncPrompt_FormatsActiveFileOrFallback()
    {
        var promptWithFile = TuiApp.GenerateSyncPrompt("src/codeunits/Posting.al");
        Assert.Contains("'src/codeunits/Posting.al'", promptWithFile);
        Assert.Contains("inspect the changes", promptWithFile);

        var promptWithoutFile = TuiApp.GenerateSyncPrompt(null);
        Assert.Contains("inspect the workspace status/diff", promptWithoutFile);
        Assert.DoesNotContain("''", promptWithoutFile);
    }
}

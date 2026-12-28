using Noah.Cli;
using Noah.Sdk.LLM;

namespace Noah.Core.Tests;

public sealed class TuiVsCodeLaunchTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), $"irl-tui-vscode-test-{Guid.NewGuid():N}");
    private readonly string _bridgeDirectory = Path.Combine(Path.GetTempPath(), $"irl-bridge-test-{Guid.NewGuid():N}");

    private readonly HashSet<string> _answered = new();

    public TuiVsCodeLaunchTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        Directory.CreateDirectory(_bridgeDirectory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDirectory, recursive: true); } catch { }
        try { Directory.Delete(_bridgeDirectory, recursive: true); } catch { }
    }

    [Fact]
    public async Task EnsureVsCodeRunningDoesNotPromptWhenAlreadyConnected()
    {
        var llm = new FakeLlm();
        await using var agent = TestAgentFactory.Create(llm, _tempDirectory);
        var bridge = new VsCodeBridge(
            () => true,
            _bridgeDirectory,
            TimeSpan.FromSeconds(1));

        // Create handshake acknowledgement so bridge connects
        var tokenTask = Task.Run(async () =>
        {
            string? request;
            do
            {
                request = Directory.EnumerateFiles(_bridgeDirectory, "*.request").SingleOrDefault();
                if (request is null) await Task.Delay(5);
            } while (request is null);

            var token = Path.GetFileNameWithoutExtension(request);
            await File.WriteAllTextAsync(Path.Combine(_bridgeDirectory, $"{token}.connected"), "connected");
        });

        var prompted = false;
        var app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = _ => { prompted = true; return Task.FromResult(true); }
        };

        await app.EnsureVsCodeRunningAsync(CancellationToken.None);
        await tokenTask;

        Assert.False(prompted);
        Assert.Equal(VsCodeConnectionState.Connected, app.VsCodeConnection.State);
    }

    [Fact]
    public async Task EnsureVsCodeRunningPromptsAndRespectsDecline()
    {
        var llm = new FakeLlm();
        await using var agent = TestAgentFactory.Create(llm, _tempDirectory);
        var launched = false;
        var bridge = new VsCodeBridge(
            () => false,
            _ => { launched = true; return true; },
            _bridgeDirectory,
            TimeSpan.FromMilliseconds(10));

        string? promptQuestion = null;
        var app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = q =>
            {
                promptQuestion = q;
                return Task.FromResult(false); // User says 'no'
            }
        };

        await app.EnsureVsCodeRunningAsync(CancellationToken.None);

        Assert.NotNull(promptQuestion);
        Assert.Contains("VS Code is not running", promptQuestion);
        Assert.False(launched);
        Assert.Equal(VsCodeConnectionState.NotRunning, app.VsCodeConnection.State);
    }

    [Fact]
    public async Task EnsureVsCodeRunningPromptsAndLaunchesOnConfirm()
    {
        var llm = new FakeLlm();
        await using var agent = TestAgentFactory.Create(llm, _tempDirectory);
        string? launchedDirectory = null;
        var isRunning = false;

        var bridge = new VsCodeBridge(
            () => isRunning,
            dir =>
            {
                launchedDirectory = dir;
                isRunning = true;
                return true;
            },
            _bridgeDirectory,
            TimeSpan.FromSeconds(1));

        // Simulate extension acknowledging connect token
        var tokenTask = Task.Run(async () =>
        {
            string? request;
            do
            {
                request = Directory.EnumerateFiles(_bridgeDirectory, "*.request").SingleOrDefault();
                if (request is null) await Task.Delay(5);
            } while (request is null);

            var token = Path.GetFileNameWithoutExtension(request);
            await File.WriteAllTextAsync(Path.Combine(_bridgeDirectory, $"{token}.connected"), "connected");
        });

        string? promptQuestion = null;
        var app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = q =>
            {
                promptQuestion = q;
                return Task.FromResult(true); // User says 'yes'
            }
        };

        await app.EnsureVsCodeRunningAsync(CancellationToken.None);
        await tokenTask;

        Assert.NotNull(promptQuestion);
        Assert.Contains("trusted for the editor session", promptQuestion);
        Assert.Equal(_tempDirectory, launchedDirectory);
        Assert.Equal(VsCodeConnectionState.Connected, app.VsCodeConnection.State);
    }

    [Fact]
    public void VsCodeLaunchDisablesWorkspaceTrustForTheEditorSession()
    {
        var startInfo = VsCodeBridge.BuildLaunchStartInfo("code-test", _tempDirectory);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(new[] { "--disable-workspace-trust", _tempDirectory }, startInfo.ArgumentList);
    }

    [Fact]
    public async Task EnsureVsCodeRunningSetsConnectingStateDuringLaunch()
    {
        var llm = new FakeLlm();
        await using var agent = TestAgentFactory.Create(llm, _tempDirectory);
        var isRunning = false;
        VsCodeConnectionState? observedConnectingState = null;

        TuiApp? app = null;
        var bridge = new VsCodeBridge(
            () => isRunning,
            _ =>
            {
                isRunning = true;
                observedConnectingState = app!.VsCodeConnection.State;
                return true;
            },
            _bridgeDirectory,
            TimeSpan.FromSeconds(1));

        var tokenTask = Task.Run(async () =>
        {
            string? request;
            do
            {
                request = Directory.EnumerateFiles(_bridgeDirectory, "*.request").SingleOrDefault();
                if (request is null) await Task.Delay(5);
            } while (request is null);

            var token = Path.GetFileNameWithoutExtension(request);
            await File.WriteAllTextAsync(Path.Combine(_bridgeDirectory, $"{token}.connected"), "connected");
        });

        app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = _ => Task.FromResult(true)
        };

        await app.EnsureVsCodeRunningAsync(CancellationToken.None);
        await tokenTask;

        Assert.Equal(VsCodeConnectionState.Connecting, observedConnectingState);
        Assert.Equal(VsCodeConnectionState.Connected, app.VsCodeConnection.State);
    }

    [Theory]
    [InlineData(false, null, true)]   // Not running.
    [InlineData(true, "other", true)] // Running with some other folder.
    [InlineData(true, "project", false)]
    [InlineData(true, "old", false)]  // An older extension cannot say, so do not nag.
    public async Task OffersToOpenTheProjectOnlyWhenItIsNotOpen(bool running, string? window, bool asks)
    {
        await using var agent = TestAgentFactory.Create(new FakeLlm(), _tempDirectory);
        var launches = 0;
        var bridge = new VsCodeBridge(() => running, _ => { launches++; return true; }, _bridgeDirectory, TimeSpan.FromSeconds(1));
        var questions = new List<string>();
        var app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = question => { questions.Add(question); return Task.FromResult(false); }
        };
        var extension = window is null ? Task.CompletedTask : AnswerAsync(window);
        await app.CheckVsCodeAsync(CancellationToken.None);
        await extension;

        await app.OfferVsCodeAsync(CancellationToken.None);
        await app.OfferVsCodeAsync(CancellationToken.None);

        Assert.Equal(asks ? 1 : 0, questions.Count);
        if (asks) Assert.Contains("Open this project in VS Code?", questions[0]);
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task OpeningTheProjectWaitsForTheNewWindowAndLeavesTrustToVsCode()
    {
        await using var agent = TestAgentFactory.Create(new FakeLlm(), _tempDirectory);
        Task? newWindow = null;
        bool? trusted = null;
        var bridge = new VsCodeBridge(
            () => true,
            (_, trust) =>
            {
                trusted = trust;
                newWindow = Task.Run(async () => { await AnswerAsync("other"); await AnswerAsync("project"); });
                return true;
            },
            _bridgeDirectory, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        var app = new TuiApp(agent, null, null, bridge) { ConfirmHandler = _ => Task.FromResult(true) };
        var firstWindow = AnswerAsync("other");
        await app.CheckVsCodeAsync(CancellationToken.None);
        await firstWindow;

        await app.OfferVsCodeAsync(CancellationToken.None);
        await newWindow!;

        Assert.False(trusted);
        Assert.True(app.VsCodeConnection.ProjectOpen);
        Assert.Equal(new[] { _tempDirectory },
            VsCodeBridge.BuildLaunchStartInfo("code-test", _tempDirectory, trustWorkspace: false).ArgumentList);
    }

    [Fact]
    public async Task DoesNotOfferVsCodeWhenItIsNotInstalled()
    {
        await using var agent = TestAgentFactory.Create(new FakeLlm(), _tempDirectory);
        var bridge = new VsCodeBridge(() => false, _bridgeDirectory, TimeSpan.FromMilliseconds(10)) { CanOpen = false };
        var app = new TuiApp(agent, null, null, bridge)
        {
            ConfirmHandler = _ => throw new InvalidOperationException("Should not ask.")
        };
        await app.CheckVsCodeAsync(CancellationToken.None);

        await app.OfferVsCodeAsync(CancellationToken.None);
    }

    /// <summary>Answers one request the way a VS Code window would.</summary>
    private async Task AnswerAsync(string window)
    {
        string? request;
        while ((request = Directory.EnumerateFiles(_bridgeDirectory, "*.request")
                   .FirstOrDefault(file => !_answered.Contains(file))) is null)
            await Task.Delay(5);
        _answered.Add(request);
        Assert.Contains(Path.GetFileName(_tempDirectory), await File.ReadAllTextAsync(request));

        var answer = Path.Combine(_bridgeDirectory, Path.GetFileNameWithoutExtension(request));
        if (window == "project") await File.WriteAllTextAsync(answer + ".open", "open");
        await File.WriteAllTextAsync(answer + ".connected", window == "old" ? "connected" : "connected; workspace checked");
    }
}

using System.Diagnostics;
using Noah.Cli;
using Noah.Core.Engine;
using Noah.Extensions.Builtin;
using Noah.Extensions.Builtin.Tasks;
using Noah.Sdk.Extensions;
using Noah.Sdk.Models;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

public sealed class TaskCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"noah-commit-{Guid.NewGuid():N}");
    private readonly string _directory;
    private readonly FakeLlm _llm = new();

    public TaskCommitTests()
    {
        // The project sits below the repository root, with a neighbour that is not Noah's business.
        _directory = Path.Combine(_root, "project");
        Directory.CreateDirectory(_directory);
        Write("spec.md", "- [ ] 1. First \"thing\"\n- [ ] 2. Second thing\n");
    }

    public void Dispose()
    {
        // Git marks its objects read-only, which stops a recursive delete on Windows.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_directory, name), text);

    private string Git(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output.Trim();
    }

    private void CreateRepository(string ignore = "")
    {
        Git("init", "-q");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), ignore);
        File.WriteAllText(Path.Combine(_root, "neighbour.txt"), "one");
        Git("add", "-A");
        Git("commit", "-q", "-m", "Start");
    }

    private Agent CreateAgent()
    {
        var agent = TestAgentFactory.Create(_llm, _directory);
        new BuiltinExtension().Initialize(new ExtensionContext
        {
            Tools = agent.Tools,
            Hooks = agent.Hooks,
            UserInterface = agent.Services.Get<IUserInterface>(),
            Services = agent.Services,
            WorkingDirectory = _directory,
        });
        return agent;
    }

    private void EnqueueTask(string file, string summary)
    {
        EnqueueCall("fs_write", $$"""{"path":"{{file}}","content":"x"}""");
        EnqueueCall("task_complete", $$"""{"summary":"{{summary}}"}""");
    }

    private void EnqueueCall(string tool, string arguments)
        => _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, [TestAgentFactory.Call(tool, arguments)]));

    [Theory]
    [InlineData("")]
    [InlineData(".noah/\n*.secret\n")]
    public async Task EachTask_GetsItsOwnCommit(string ignore)
    {
        CreateRepository(ignore);
        File.WriteAllText(Path.Combine(_root, "neighbour.txt"), "two");
        Git("add", "neighbour.txt");
        Write("keys.secret", "hidden");
        await using var agent = CreateAgent();
        EnqueueTask("a.txt", "Built A.");
        EnqueueTask("b.txt", "Built B.");

        await new TuiApp(agent, null).RunSlashCommandAsync("/tasks spec.md --auto --commit --check exit 0", CancellationToken.None);

        Assert.Equal("Task 2: Second thing\nTask 1: First \"thing\"\nStart", Git("log", "--format=%s").ReplaceLineEndings("\n"));
        Assert.Equal("Built B.", Git("log", "-1", "--format=%b"));
        Assert.Equal("project/b.txt\nproject/spec.md", Git("show", "--format=", "--name-only").ReplaceLineEndings("\n"));
        var tracked = Git("ls-files");
        Assert.Contains("project/a.txt", tracked);
        Assert.DoesNotContain(".noah", tracked);
        Assert.Equal(ignore.Length == 0, tracked.Contains("keys.secret"));
        // Staged beforehand by the user, elsewhere in the repository.
        Assert.Equal("neighbour.txt", Git("diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task WithoutTheOption_NothingIsCommitted()
    {
        CreateRepository();
        await using var agent = CreateAgent();
        EnqueueTask("a.txt", "Built A.");
        EnqueueTask("b.txt", "Built B.");

        await new TuiApp(agent, null).RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        Assert.Equal("Start", Git("log", "--format=%s"));
    }

    [Fact]
    public async Task AFailedCommit_DoesNotStopTheRun()
    {
        if (OperatingSystem.IsWindows()) return;
        CreateRepository();
        var hook = Path.Combine(_root, ".git", "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\necho refused by hook >&2\nexit 1\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var agent = CreateAgent();
        EnqueueTask("a.txt", "Built A.");
        EnqueueTask("b.txt", "Built B.");

        await new TuiApp(agent, null).RunSlashCommandAsync("/tasks spec.md --auto --commit --check exit 0", CancellationToken.None);

        Assert.All(TaskFile.Read(Path.Combine(_directory, "spec.md")), item => Assert.True(item.Done));
        Assert.Equal("Start", Git("log", "--format=%s"));
        var result = await TaskCommit.RunAsync(_directory, TaskFile.Read(Path.Combine(_directory, "spec.md"))[0], null);
        Assert.Equal(TaskCommitOutcome.Failed, result.Outcome);
        Assert.Contains("refused by hook", result.Detail);
    }

    [Fact]
    public async Task TurningItOnLater_IsRememberedAndCoversTasksChecked_ByHand()
    {
        CreateRepository();
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        _llm.Enqueue(ChatMessage.Assistant("Not finished."));
        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);
        Assert.False(app.CurrentTaskRun!.Commit);

        await app.RunSlashCommandAsync("/tasks commit", CancellationToken.None);
        Assert.True(TaskRun.Restore(_directory)!.Commit);
        await app.RunSlashCommandAsync("/tasks done", CancellationToken.None);

        Assert.Equal("Task 1: First \"thing\"", Git("log", "-1", "--format=%s"));
        await app.RunSlashCommandAsync("/tasks commit off", CancellationToken.None);
        Assert.False(TaskRun.Restore(_directory)!.Commit);
    }

    [Fact]
    public async Task OutsideARepository_ItCannotBeTurnedOn()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);

        await app.RunSlashCommandAsync("/tasks spec.md --auto --commit --check exit 0", CancellationToken.None);

        Assert.Null(app.CurrentTaskRun);
        Assert.Empty(_llm.Requests);
    }

    [Fact]
    public async Task NothingChanged_IsNotAnError()
    {
        CreateRepository();

        var result = await TaskCommit.RunAsync(_directory, TaskFile.Read(Path.Combine(_directory, "spec.md"))[0], "x");

        Assert.Equal(TaskCommitOutcome.NothingToCommit, result.Outcome);
    }
}

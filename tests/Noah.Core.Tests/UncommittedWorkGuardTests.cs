using System.Text.Json;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public sealed class UncommittedWorkGuardTests
{
    [Theory]
    [InlineData("rm out.jsonl err")]
    [InlineData("git status && rm -f notes.txt")]
    [InlineData("ls | xargs rm")]
    [InlineData("sh -c 'rm notes.txt'")]
    [InlineData("/bin/rm notes.txt")]
    [InlineData("mv notes.txt /tmp/")]
    [InlineData("find . -name '*.txt' -delete")]
    [InlineData("Remove-Item notes.txt")]
    [InlineData("git stash")]
    [InlineData("git stash -u -m \"temp\" && git status")]
    [InlineData("git -C . clean -fd")]
    [InlineData("git add -A && git commit -m wip")]
    [InlineData("git reset --hard")]
    [InlineData("git checkout -- .")]
    public void ClearsWork_RecognizesCleanup(string command)
        => Assert.True(UncommittedWorkGuard.ClearsWork(command));

    [Theory]
    [InlineData("git status --porcelain")]
    [InlineData("git diff --stat")]
    [InlineData("git log --oneline -1")]
    [InlineData("git stash list")]
    [InlineData("cat rm.txt")]
    [InlineData("grep -rn remove src")]
    [InlineData("dotnet format --verify-no-changes")]
    public void ClearsWork_AllowsReadOnlyCommands(string command)
        => Assert.False(UncommittedWorkGuard.ClearsWork(command));

    [Fact]
    public async Task Guard_IsInactiveUntilRefusal_AndLiftsWhenTreeIsClean()
    {
        var git = new StatusRunner { Output = "?? notes.txt" };
        var guard = new UncommittedWorkGuard(git, ".");
        Assert.Equal("shell_exec", (await Evaluate(guard, "rm notes.txt")).ToolName);

        await Refuse(guard);
        var blocked = await Evaluate(guard, "git stash -u");
        Assert.Equal("guard_blocked", blocked.ToolName);
        Assert.Contains("ask them", blocked.Arguments.GetProperty("reason").GetString());
        Assert.Equal("shell_exec", (await Evaluate(guard, "git status")).ToolName);

        git.Output = "";
        Assert.Equal("shell_exec", (await Evaluate(guard, "rm temp.txt")).ToolName);
        git.Output = "?? later.txt";
        Assert.Equal("shell_exec", (await Evaluate(guard, "rm later.txt")).ToolName);
    }

    [Fact]
    public async Task Guard_BlocksWhenStatusCannotBeRead_AndResetsWithSession()
    {
        var guard = new UncommittedWorkGuard(new StatusRunner { Ok = false }, ".");
        await Refuse(guard);
        Assert.Equal("guard_blocked", (await Evaluate(guard, "rm notes.txt")).ToolName);

        guard.Reset();
        Assert.Equal("shell_exec", (await Evaluate(guard, "rm notes.txt")).ToolName);
    }

    [Fact]
    public async Task Extension_WiresGuardIntoTheAgentLoop()
    {
        var root = Path.Combine(Path.GetTempPath(), $"noah-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var git = new ProcessAlGitRunner();
            Assert.True((await git.RunAsync(root, ["init", "-b", "main"], CancellationToken.None)).Ok);
            var notes = Path.Combine(root, "notes.txt");
            await File.WriteAllTextAsync(notes, "unsaved");

            var llm = new FakeLlm();
            llm.Enqueue(CallMessage("al_workflow", """{"action":"initialize","title":"Demo","prompt":"Demo","questions":[]}"""));
            llm.Enqueue(CallMessage("shell_exec", """{"command":"rm notes.txt"}"""));
            llm.Enqueue(ChatMessage.Assistant("Please handle notes.txt."));
            await using var agent = TestAgentFactory.Create(llm, root);
            var context = new Noah.Sdk.Extensions.ExtensionContext
            {
                Tools = agent.Tools,
                Hooks = agent.Hooks,
                UserInterface = new Noah.Core.UI.NullUserInterface(),
                Services = agent.Services,
                WorkingDirectory = root,
            };
            new Noah.Extensions.Builtin.BuiltinExtension().Initialize(context);
            new BusinessCentralExtension().Initialize(context);

            await agent.SendAsync("start", CancellationToken.None);

            Assert.True(File.Exists(notes));
            var results = llm.Requests[^1].Messages.Where(m => m.Role == MessageRole.Tool).ToList();
            Assert.Contains("belong to the developer", results[0].Content);
            Assert.Contains("Blocked by guards", results[1].Content);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    private static ChatMessage CallMessage(string tool, string arguments)
        => new(MessageRole.Assistant, null, [TestAgentFactory.Call(tool, arguments)]);

    private static Task Refuse(UncommittedWorkGuard guard)
        => guard.ObserveAsync(
            new ToolResultArgs("al_workflow", "Error: " + UncommittedWorkGuard.RefusalMessage, true),
            CancellationToken.None);

    private static Task<ToolCallArgs> Evaluate(UncommittedWorkGuard guard, string command)
        => guard.EvaluateAsync(
            new ToolCallArgs("shell_exec", NoahJson.Parse(JsonSerializer.Serialize(new { command })), null!),
            CancellationToken.None);

    private sealed class StatusRunner : IAlGitRunner
    {
        public bool Ok { get; init; } = true;
        public string Output { get; set; } = "";

        public Task<AlGitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct)
            => Task.FromResult(new AlGitCommandResult(Ok, Output, string.Empty));
    }
}

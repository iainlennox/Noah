using System.Diagnostics;
using System.Text.Json;
using Noah.Cli;
using Noah.Core.Context;
using Noah.Core.Engine;
using Noah.Extensions.Builtin;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Extensions;
using Noah.Sdk.Json;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

/// <summary>Moving between the tasks of an approved Business Central plan.</summary>
public sealed class BusinessCentralTaskTests : IDisposable
{
    private const string Branch = "noah/test-12345678";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"noah-bc-{Guid.NewGuid():N}");
    private readonly string _directory;
    private readonly FakeLlm _llm = new();

    public BusinessCentralTaskTests()
    {
        _directory = Path.Combine(_root, "app");
        Directory.CreateDirectory(_directory);
        Write("app.json", "{}");
        Git("init", "-q");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        Git("add", "-A");
        Git("commit", "-q", "-m", "Start");
        Git("switch", "-q", "-c", Branch);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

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
        return output.Trim().ReplaceLineEndings("\n");
    }

    private void SaveWorkflow(params string[] statuses)
        => Write(AlWorkflowTool.StatePath, NoahJson.Serialize(new
        {
            workflowId = "12345678",
            title = "Loyalty points",
            prompt = "Add points",
            specification = "Points per sale.",
            confirmed = true,
            specificationReview = "approved",
            planConfirmed = true,
            planReview = "approved",
            phase = "implementing",
            branch = Branch,
            createdOn = "2026-12-27",
            tasks = statuses.Select((status, index) => new { number = index + 1, title = $"Part {index + 1}", status }),
        }));

    private JsonElement Workflow()
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, AlWorkflowTool.StatePath))).RootElement;

    private Agent CreateAgent(BusinessCentralTaskOptions? options = null)
    {
        var agent = TestAgentFactory.Create(_llm, _directory);
        agent.Services.RegisterInstance(options ?? new BusinessCentralTaskOptions());
        var context = new ExtensionContext
        {
            Tools = agent.Tools,
            Hooks = agent.Hooks,
            UserInterface = agent.Services.Get<IUserInterface>(),
            Services = agent.Services,
            WorkingDirectory = _directory,
        };
        new BuiltinExtension().Initialize(context);
        new BusinessCentralExtension().Initialize(context);
        var skill = Path.Combine(_root, ".git", "skills", "business-central-al");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\ndescription: Test.\n---\n\nInstructions");
        agent.Skills.Add(new FileSystemSkillProvider(Path.GetDirectoryName(skill)!));
        return agent;
    }

    private async Task<TuiApp> OpenAsync(Agent agent)
    {
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ => Task.FromResult(true),
            SelectHandler = (_, choices) => Task.FromResult(choices.Count - 1),
        };
        await app.ActivateBusinessCentralAsync(CancellationToken.None);
        Assert.NotNull(agent.Context.SystemOverride);
        return app;
    }

    private void Call(params (string Tool, string Arguments)[] calls)
        => _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null,
            calls.Select(call => TestAgentFactory.Call(call.Tool, call.Arguments)).ToArray()));

    private void Say(string text) => _llm.Enqueue(ChatMessage.Assistant(text));

    private static (string, string) Start(int number) => ("al_workflow", $$"""{"action":"start","taskNumber":{{number}}}""");

    private static (string, string) Complete(int number, string summary)
        => ("al_workflow", $$"""{"action":"complete","taskNumber":{{number}},"summary":"{{summary}}"}""");

    [Fact]
    public async Task EachTask_GetsAFreshConversationAndACommit_WithReviewStillOn()
    {
        SaveWorkflow("in_progress", "pending", "pending");
        Write("a.al", "// first");
        Write(".alpackages/base.app", "symbols");
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        // The start in the same reply must wait for the new conversation.
        Call(Complete(1, "Built the table."), Start(2));
        Say("Task 1 done.");
        Call(Start(2));
        Call(("fs_edit", """{"path":"a.al","oldText":"first","newText":"changed"}"""), ("shell_exec", """{"command":"echo x > b.al"}"""));
        Say("Blocked, so waiting for review.");

        await app.RunTurnAsync("Carry on with the plan", CancellationToken.None);

        Assert.Equal("Task 1: Part 1\nStart", Git("log", "--format=%s"));
        Assert.Equal("Built the table.", Git("log", "-1", "--format=%b"));
        var files = Git("show", "--format=", "--name-only");
        Assert.Contains("app/a.al", files);
        Assert.Contains("app/Docs/implementation-plan.md", files);
        Assert.DoesNotContain(".noah", files);
        Assert.DoesNotContain(".alpackages", files);

        var tasks = Workflow().GetProperty("tasks");
        Assert.Equal("Built the table.", tasks[0].GetProperty("summary").GetString());
        Assert.Equal("in_progress", tasks[1].GetProperty("status").GetString());

        var fresh = _llm.Requests[2];
        Assert.DoesNotContain(fresh.Messages, message => message.Content?.Contains("Carry on with the plan") == true);
        Assert.Contains(fresh.Messages, message => message.Role == MessageRole.User && message.Content!.Contains("with task 2, and only that task"));
        Assert.Contains("### Loaded skill: business-central-al", agent.Context.SystemOverride);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(agent.Context.SystemOverride!, "### Loaded skill: business-central-al"));
        // The review rules survived the new conversation.
        Assert.Equal("// first", File.ReadAllText(Path.Combine(_directory, "a.al")));
        Assert.False(File.Exists(Path.Combine(_directory, "b.al")));
        Assert.Contains(agent.Tree.Linearize(), message => message.Content?.Contains("vscode_review") == true && message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task ConfirmingThePlan_StartsTheFirstTaskFresh()
    {
        SaveWorkflow("pending", "pending");
        var path = Path.Combine(_directory, AlWorkflowTool.StatePath);
        File.WriteAllText(path, File.ReadAllText(path)
            .Replace("\"planConfirmed\": true", "\"planConfirmed\": false").Replace("\"planConfirmed\":true", "\"planConfirmed\":false")
            .Replace("\"implementing\"", "\"awaiting-plan-confirmation\""));
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        Call(("al_workflow", """{"action":"confirm_plan"}"""));
        Say("Confirmed.");
        Say("Starting.");

        await app.RunTurnAsync("Yes", CancellationToken.None);

        Assert.Contains(agent.Tree.Linearize(), message => message.Content?.Contains("with task 1, and only that task") == true);
        Assert.Equal("Start", Git("log", "--format=%s"));
    }

    [Fact]
    public async Task AnUnfinishedPlan_IsNotStartedUntilItIsApproved()
    {
        SaveWorkflow("pending");
        var path = Path.Combine(_directory, AlWorkflowTool.StatePath);
        File.WriteAllText(path, File.ReadAllText(path)
            .Replace("\"planConfirmed\": true", "\"planConfirmed\": false").Replace("\"planConfirmed\":true", "\"planConfirmed\":false")
            .Replace("\"implementing\"", "\"awaiting-plan-confirmation\""));
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        Say("Please review the plan.");

        await app.SubmitMessageAsync("continue", CancellationToken.None);

        Assert.Single(_llm.Requests);
        Assert.Contains(agent.Tree.Linearize(), message => message.Content == "continue");
    }

    [Fact]
    public async Task Continue_AfterARestart_StartsTheNextTaskFresh()
    {
        SaveWorkflow("complete", "pending");
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        Say("Working on it.");

        await app.SubmitMessageAsync("continue", CancellationToken.None);

        Assert.Contains(Assert.Single(_llm.Requests).Messages, message => message.Content?.Contains("with task 2") == true);
    }

    [Fact]
    public async Task TheLastTask_EndsInTheSameConversation()
    {
        SaveWorkflow("complete", "in_progress");
        Write("README.md", "Points");
        Write("CHANGELOG.md", "Points");
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        Call(Complete(2, "Finished."));
        Call(("al_workflow", """{"action":"status"}"""));
        Say("All done.");

        await app.RunTurnAsync("Finish", CancellationToken.None);

        Assert.Equal(3, _llm.Requests.Count);
        Assert.Contains(agent.Tree.Linearize(), message => message.Content == "Finish");
        Assert.Equal("complete", Workflow().GetProperty("phase").GetString());
        Assert.Equal("Task 2: Part 2", Git("log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task BothCanBeTurnedOff()
    {
        SaveWorkflow("in_progress", "pending");
        await using var agent = CreateAgent(new BusinessCentralTaskOptions { FreshContext = false, Commit = false });
        var app = await OpenAsync(agent);
        Call(Complete(1, "Built."));
        Call(Start(2));
        Say("On task 2.");

        await app.RunTurnAsync("Go ahead with it", CancellationToken.None);

        Assert.Equal("Start", Git("log", "--format=%s"));
        Assert.Equal("in_progress", Workflow().GetProperty("tasks")[1].GetProperty("status").GetString());
        Assert.Contains(agent.Tree.Linearize(), message => message.Content == "Go ahead with it");
    }

    [Fact]
    public async Task AFailedCommit_IsReportedAndTheTaskStaysComplete()
    {
        if (OperatingSystem.IsWindows()) return;
        SaveWorkflow("in_progress", "pending");
        var hook = Path.Combine(_root, ".git", "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\necho refused by hook >&2\nexit 1\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var agent = CreateAgent();

        var result = await RunWorkflowAsync(agent, """{"action":"complete","taskNumber":1}""");

        Assert.False(result.GetProperty("commit").GetProperty("committed").GetBoolean());
        Assert.Contains("refused by hook", result.GetProperty("commit").GetProperty("message").GetString());
        Assert.Equal("complete", Workflow().GetProperty("tasks")[0].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(".noah/\n.alpackages/\n*.app\n")]
    public async Task Commits_CoverTheWholeRepository_AndWorkWithIgnoredFolders(string ignore)
    {
        SaveWorkflow("in_progress", "pending");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), ignore);
        Write(".alpackages/base.app", "symbols");
        Directory.CreateDirectory(Path.Combine(_root, "test"));
        File.WriteAllText(Path.Combine(_root, "test", "Points.Test.al"), "// test");
        await using var agent = CreateAgent();

        var result = await RunWorkflowAsync(agent, """{"action":"complete","taskNumber":1}""");

        Assert.True(result.GetProperty("commit").GetProperty("committed").GetBoolean(), result.ToString());
        var tracked = Git("ls-files");
        Assert.Contains("test/Points.Test.al", tracked);
        Assert.DoesNotContain("base.app", tracked);
        Assert.DoesNotContain(".noah/", tracked);
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, ".noah"), "*.tmp"));
    }

    [Fact]
    public async Task Evidence_LastsUntilTheWorkflowIsFinished()
    {
        SaveWorkflow("in_progress", "pending");
        await using var agent = CreateAgent();
        var evidence = new VerificationEvidenceStore();
        await evidence.RecordAsync(_directory, "fetch", "x", "https://learn.microsoft.com/a", "# Title\nText", CancellationToken.None);
        var tool = new AlWorkflowTool(new BusinessCentralAuthoringOptions(), new GitAlRepositorySynchronizer(), evidence);

        var status = JsonDocument.Parse((await tool.ExecuteAsync(
            Context(agent), NoahJson.Parse("""{"action":"status"}"""), CancellationToken.None)).ToText()).RootElement;

        Assert.Equal("Title", status.GetProperty("documentationEvidence")[0].GetProperty("title").GetString());
        Assert.True(AlWorkflowTool.IsImplementing(_directory));
        SaveWorkflow("complete");
        var path = Path.Combine(_directory, AlWorkflowTool.StatePath);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"implementing\"", "\"complete\""));
        Assert.False(AlWorkflowTool.IsImplementing(_directory));
        File.WriteAllText(path, "{ damaged");
        Assert.False(AlWorkflowTool.IsImplementing(_directory));
    }

    private ToolContext Context(Agent agent) => new()
    {
        WorkingDirectory = _directory,
        Services = agent.Services,
        UserInterface = agent.Services.Get<IUserInterface>(),
    };

    private async Task<JsonElement> RunWorkflowAsync(Agent agent, string arguments)
    {
        Assert.True(agent.Tools.TryGet("al_workflow", out var tool));
        var result = await tool!.ExecuteAsync(
            Context(agent), NoahJson.Parse(arguments), CancellationToken.None);
        Assert.False(result.IsError, result.ToText());
        return JsonDocument.Parse(result.ToText()).RootElement;
    }

    [Fact]
    public async Task FinishedTasks_RecordHowLongTheyTook()
    {
        SaveWorkflow("in_progress", "pending", "pending");
        await using var agent = CreateAgent();
        var app = await OpenAsync(agent);
        Call(Complete(1, "One."));
        Say("Done.");
        Call(Start(2));
        Call(Complete(2, "Two."));
        Say("Done.");
        Say("Stopping.");

        await app.RunTurnAsync("Carry on with the plan", CancellationToken.None);

        var tasks = Workflow().GetProperty("tasks");
        // Task 1 was started by an earlier version, which kept no start time.
        Assert.False(tasks[0].TryGetProperty("seconds", out var unknown) && unknown.ValueKind != JsonValueKind.Null);
        Assert.InRange(tasks[1].GetProperty("seconds").GetDouble(), 0, 60);
    }
}

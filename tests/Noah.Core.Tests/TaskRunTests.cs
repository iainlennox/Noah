using Noah.Cli;
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Extensions.Builtin;
using Noah.Extensions.Builtin.Tasks;
using Noah.Sdk.Extensions;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

public sealed class TaskRunTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-taskrun-{Guid.NewGuid():N}");
    private readonly FakeLlm _llm = new();

    private const string TaskList = "- [ ] 1. First thing\n- [ ] 2. Second thing\n";

    public TaskRunTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SpecPath, TaskList);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string SpecPath => Path.Combine(_directory, "spec.md");

    private string Marks => string.Concat(TaskFile.Read(SpecPath).Select(item => item.Done ? 'x' : '-'));

    // "test -f ok" passes once a file named ok exists.
    private static string FileCheck => OperatingSystem.IsWindows() ? "if exist ok (exit 0) else (exit 1)" : "test -f ok";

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

    private void EnqueueCall(string tool, string arguments)
        => _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, [TestAgentFactory.Call(tool, arguments)]));

    private void EnqueueComplete(string summary) => EnqueueCall("task_complete", $$"""{"summary":"{{summary}}"}""");

    private void EnqueueText(string text) => _llm.Enqueue(ChatMessage.Assistant(text));

    private static string LastUser(ChatRequest request)
        => request.Messages.Last(message => message.Role == MessageRole.User).Content!;

    private static int Users(ChatRequest request) => request.Messages.Count(message => message.Role == MessageRole.User);

    [Fact]
    public async Task Auto_RunsEveryTaskWithAFreshContextAndHandover()
    {
        await using var agent = CreateAgent();
        var store = new SessionFileStore(Path.Combine(_directory, ".noah", "session.json"));
        var app = new TuiApp(agent, store);
        EnqueueText("SECRETCHATTER, not done yet.");
        EnqueueComplete("Built the FIRSTWIDGET.");
        EnqueueComplete("Built the second.");

        await app.RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        Assert.Equal("xx", Marks);
        Assert.Equal(3, _llm.Requests.Count);
        var second = _llm.Requests[2];
        Assert.Equal(1, Users(second));
        Assert.Contains("Do task 2 in spec.md", LastUser(second));
        Assert.Contains("- 1: Built the FIRSTWIDGET.", LastUser(second));
        Assert.DoesNotContain(second.Messages, message => message.Content?.Contains("SECRETCHATTER") == true);
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, ".noah", "sessions")));
        Assert.Null(app.CurrentTaskRun);
        Assert.False(agent.Tools.TryGet(TaskCompleteTool.Name, out _));
    }

    [Fact]
    public async Task FailingCheck_KeepsTheTaskOpenAndShowsTheModelWhy()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null) { SelectHandler = (_, _) => Task.FromResult(1) };
        EnqueueComplete("Too early.");
        _llm.Enqueue(request =>
        {
            Assert.Contains("still open", request.Messages[^1].Content);
            Assert.Equal("--", Marks);
            File.WriteAllText(Path.Combine(_directory, "ok"), "");
            return new ChatMessage(MessageRole.Assistant, null, [TestAgentFactory.Call("task_complete", """{"summary":"Fixed."}""")]);
        });

        await app.RunSlashCommandAsync($"/tasks spec.md --check {FileCheck}", CancellationToken.None);

        Assert.Equal("x-", Marks);
        Assert.Equal("Fixed.", Assert.Single(app.CurrentTaskRun!.Notes).Summary);
    }

    [Fact]
    public async Task Manual_AsksBeforeClearingTheContext()
    {
        await using var agent = CreateAgent();
        var questions = new List<string>();
        var answers = new Queue<int>([1]);
        var app = new TuiApp(agent, null)
        {
            SelectHandler = (question, _) => { questions.Add(question); return Task.FromResult(answers.Dequeue()); },
        };
        EnqueueComplete("One.");

        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);

        Assert.Contains("Next is task 2: Second thing", Assert.Single(questions));
        Assert.NotEmpty(agent.Tree.Linearize());
        Assert.Single(_llm.Requests);

        EnqueueText("Working.");
        await app.RunSlashCommandAsync("/tasks next", CancellationToken.None);
        Assert.Equal(1, Users(_llm.Requests[^1]));
        Assert.Contains("Do task 2", LastUser(_llm.Requests[^1]));
        Assert.Equal("2", app.CurrentTaskRun!.Active!.Id);
    }

    [Fact]
    public async Task BoxesTickedByTheModel_ArePutBackAndTriggerTheCheck()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null) { SelectHandler = (_, _) => Task.FromResult(1) };
        _llm.Enqueue(_ =>
        {
            File.WriteAllText(SpecPath, TaskList.Replace("[ ]", "[x]"));
            return ChatMessage.Assistant("I ticked everything.");
        });

        await app.RunSlashCommandAsync($"/tasks spec.md --check {FileCheck}", CancellationToken.None);
        Assert.Equal("--", Marks);
        Assert.Equal(1, app.CurrentTaskRun!.FailedChecks);

        // Once the check can pass, the user can finish the task without the model.
        File.WriteAllText(Path.Combine(_directory, "ok"), "");
        await app.RunSlashCommandAsync("/tasks done", CancellationToken.None);
        Assert.Equal("x-", Marks);
        Assert.Equal("I ticked everything.", Assert.Single(app.CurrentTaskRun.Notes).Summary);
    }

    [Fact]
    public async Task ToolsAreBlockedOnceTheTaskIsComplete()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null) { SelectHandler = (_, _) => Task.FromResult(1) };
        _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null, [
            TestAgentFactory.Call("task_complete", """{"summary":"One."}"""),
            TestAgentFactory.Call("fs_write", """{"path":"next.txt","content":"running on"}""")]));
        EnqueueCall("fs_write", """{"path":"chat.txt","content":"asked for"}""");
        EnqueueText("Written.");

        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(_directory, "next.txt")));

        await app.RunTurnAsync("write chat.txt", CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(_directory, "chat.txt")));
    }

    [Fact]
    public async Task Auto_StopsWhenNothingChanges()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        for (var i = 0; i < 20; i++) EnqueueText("Thinking about it.");

        await app.RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        Assert.Equal(2, _llm.Requests.Count);
        Assert.Contains("is still open", LastUser(_llm.Requests[1]));
        Assert.Equal("1", app.CurrentTaskRun!.Active!.Id);
    }

    private static bool IsNudged(ChatRequest request)
        => request.Messages[^1].Content?.Contains("without changing a file") == true;

    [Fact]
    public async Task ReadingWithoutWriting_IsNudgedAndTheNextPromptNarrowsTheWork()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        for (var i = 0; i < 31; i++) EnqueueCall("fs_read", """{"path":"spec.md"}""");
        EnqueueText("Still looking.");
        EnqueueText("Still looking.");

        await app.RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        // Request n + 1 carries the result of call n.
        var nudged = Enumerable.Range(0, _llm.Requests.Count).Where(i => IsNudged(_llm.Requests[i])).ToArray();
        Assert.Equal([20, 30], nudged);
        Assert.StartsWith("spec.md (2 lines)\n- [ ] 1. First thing", _llm.Requests[20].Messages[^1].Content);
        Assert.Contains("do not survey the project again", LastUser(_llm.Requests[^1]));
    }

    [Theory]
    [InlineData("fs_write", """{"path":"new.txt","content":"x"}""")]
    [InlineData("shell_exec", """{"command":"echo x > new.txt"}""")]
    public async Task ChangingAFile_RestartsTheCount(string tool, string arguments)
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        for (var i = 0; i < 10; i++) EnqueueCall("fs_read", """{"path":"spec.md"}""");
        EnqueueCall(tool, arguments);
        for (var i = 0; i < 20; i++) EnqueueCall("fs_read", """{"path":"spec.md"}""");
        EnqueueText("Paused.");

        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);

        Assert.DoesNotContain(_llm.Requests, IsNudged);
        Assert.True(File.Exists(Path.Combine(_directory, "new.txt")));
    }

    [Fact]
    public async Task ANewTask_StartsItsOwnCount()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        for (var task = 0; task < 2; task++)
        {
            for (var i = 0; i < 15; i++) EnqueueCall("fs_read", """{"path":"spec.md"}""");
            EnqueueComplete("Done.");
        }

        await app.RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        Assert.Equal("xx", Marks);
        Assert.DoesNotContain(_llm.Requests, IsNudged);
    }

    [Fact]
    public async Task Auto_StopsWhenATurnFails()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        _llm.EnqueueException(new InvalidOperationException("server gone"));

        await app.RunSlashCommandAsync("/tasks spec.md --auto --check exit 0", CancellationToken.None);

        Assert.Single(_llm.Requests);
        Assert.Equal("--", Marks);
        Assert.NotNull(app.CurrentTaskRun!.Active);
    }

    [Fact]
    public async Task List_SurvivesARestartAndANewSession()
    {
        await using (var agent = CreateAgent())
        {
            var app = new TuiApp(agent, null) { SelectHandler = (_, _) => Task.FromResult(1) };
            EnqueueComplete("One.");
            await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);
        }

        await using var restarted = CreateAgent();
        var second = new TuiApp(restarted, null);
        second.RestoreTaskRun();
        Assert.Equal("2", second.CurrentTaskRun!.Next!.Id);
        Assert.Equal("exit 0", second.CurrentTaskRun.Check);

        EnqueueText("Started.");
        await second.RunSlashCommandAsync("/tasks next", CancellationToken.None);
        Assert.Contains("- 1: One.", LastUser(_llm.Requests[^1]));
        await second.RunSlashCommandAsync("/new", CancellationToken.None);
        Assert.NotNull(second.CurrentTaskRun);
        Assert.Null(second.CurrentTaskRun.Active);

        await second.RunSlashCommandAsync("/tasks stop", CancellationToken.None);
        Assert.Null(TaskRun.Restore(_directory));
    }

    [Fact]
    public async Task Continue_AfterClosingEarlyInATask_ResumesTheAutomaticRun()
    {
        var run = TaskRun.Create(_directory, "spec.md", "exit 0", auto: true);
        run.Begin(run.Next!);
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        app.RestoreTaskRun();
        Assert.Null(app.CurrentTaskRun!.Active);
        EnqueueComplete("One.");
        EnqueueComplete("Two.");

        await app.SubmitMessageAsync("Continue", CancellationToken.None);

        Assert.StartsWith("Do task 1 in spec.md", LastUser(_llm.Requests[0]));
        Assert.Equal("xx", Marks);
    }

    [Fact]
    public async Task Continue_StaysAMessageWhenTheUserKeptAFinishedTasksConversation()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null) { SelectHandler = (_, _) => Task.FromResult(1) };
        EnqueueComplete("One.");
        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);
        EnqueueText("More detail.");

        await app.SubmitMessageAsync("continue", CancellationToken.None);

        Assert.Equal("continue", LastUser(_llm.Requests[^1]));
        Assert.Equal("x-", Marks);
    }

    [Fact]
    public async Task Continue_StaysAMessageWhileATaskIsInProgress()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        EnqueueText("Stopped early.");
        await app.RunSlashCommandAsync("/tasks spec.md --check exit 0", CancellationToken.None);
        EnqueueText("Carrying on.");

        await app.SubmitMessageAsync("continue", CancellationToken.None);

        Assert.Equal("continue", LastUser(_llm.Requests[^1]));
        Assert.Equal(2, Users(_llm.Requests[^1]));
    }

    [Fact]
    public async Task Check_ReportsTimeoutsAndKeepsBothEndsOfLongOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        var slow = await TaskCheck.RunAsync("sleep 30", _directory, CancellationToken.None, TimeSpan.FromMilliseconds(200));
        Assert.False(slow.Passed);
        Assert.Contains("Timed out", slow.Output);

        var noisy = await TaskCheck.RunAsync("echo FIRST; seq 1 20000; echo LAST; exit 3", _directory, CancellationToken.None);
        Assert.False(noisy.Passed);
        Assert.Contains("Exit code 3", noisy.Output);
        Assert.Contains("FIRST", noisy.Output);
        Assert.EndsWith("LAST", noisy.Output);
        Assert.True(noisy.Output.Length < 13_000);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public void Advance(int seconds) => _seconds += seconds;
    }

    [Fact]
    public async Task TaskTime_CountsWorkAcrossTurnsAndRestartsButNotWaiting()
    {
        var clock = new ManualClock();
        var run = TaskRun.Create(_directory, "spec.md", null, auto: false, clock: clock);
        run.Begin(run.Next!);
        Assert.Null(run.TimeSpent(run.Active!));
        run.BeginTurn();
        clock.Advance(60);
        run.EndTurn();
        clock.Advance(5_000); // waiting for the user

        run = TaskRun.Restore(_directory, clock)!;
        run.BeginTurn();
        clock.Advance(30);
        Assert.True((await run.CompleteAsync("One.", CancellationToken.None)).Completed);
        clock.Advance(10); // the closing summary
        run.EndTurn();

        Assert.Equal(TimeSpan.FromSeconds(90), run.TimeSpent(run.Items[0]));
        Assert.Null(run.TimeSpent(run.Items[1]));
        Assert.Null(run.TotalTime);

        // Opening the list again keeps finished times; doing a finished task again starts over.
        run = TaskRun.Create(_directory, "spec.md", null, auto: false, clock: clock);
        Assert.Equal(TimeSpan.FromSeconds(90), run.TimeSpent(run.Items[0]));
        TaskFile.SetDone(SpecPath, run.Items[0].Key, done: false);
        run.Begin(run.Next!);
        Assert.Null(run.TimeSpent(run.Items[0]));
    }

    [Fact]
    public async Task TotalTime_AddsUpEveryTask()
    {
        var clock = new ManualClock();
        var run = TaskRun.Create(_directory, "spec.md", null, auto: false, clock: clock);
        while (run.Next is { } next)
        {
            run.Begin(next);
            run.BeginTurn();
            clock.Advance(100);
            Assert.True((await run.CompleteAsync("Done.", CancellationToken.None)).Completed);
            run.EndTurn();
            clock.Advance(7);
        }

        Assert.Equal(TimeSpan.FromSeconds(100 * run.Items.Count), run.TotalTime);
    }

    [Fact]
    public void RunClock_LeavesOutTheTimeItWasStopped()
    {
        var time = new ManualClock();
        time.Advance(1_000);
        var clock = new RunClock(time);
        time.Advance(60);
        clock.Resume(); // already running
        clock.Stop();
        time.Advance(500);
        clock.Stop(); // still counts from the first stop
        Assert.True(clock.Stopped);
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Elapsed);

        clock.Resume();
        time.Advance(5);
        Assert.False(clock.Stopped);
        Assert.Equal(TimeSpan.FromSeconds(65), clock.Elapsed);
    }

    [Fact]
    public void TaskTimes_AreOptionalInListsSavedByEarlierVersions()
    {
        Directory.CreateDirectory(Path.Combine(_directory, ".noah"));
        File.WriteAllText(Path.Combine(_directory, TaskRun.StatePath),
            """{"file":"spec.md","auto":true,"running":true,"activeKey":"1","notes":[],"commit":true}""");

        var run = TaskRun.Restore(_directory)!;

        Assert.Equal("1", run.Active!.Id);
        Assert.Null(run.TimeSpent(run.Active));
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(59.9, "59s")]
    [InlineData(60, "1m 00s")]
    [InlineData(725, "12m 05s")]
    [InlineData(3600, "1h 00m")]
    [InlineData(93_840, "26h 04m")]
    public void Durations_AreShort(double seconds, string expected)
        => Assert.Equal(expected, TuiApp.FormatDuration(TimeSpan.FromSeconds(seconds)));
}

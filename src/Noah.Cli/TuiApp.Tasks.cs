using Noah.Extensions.Builtin.Tasks;
using Noah.Sdk.Agent;
using Noah.Sdk.Models;

namespace Noah.Cli;

/// <summary>
/// The /tasks command: works through the tick boxes of a Markdown file, giving each
/// task a fresh conversation. State and rules live in <see cref="TaskRun"/>.
/// </summary>
public sealed partial class TuiApp
{
    private const int MaxAutoContinuations = 5;

    private TaskRun? _taskRun;
    private bool _taskHookRegistered;
    private bool _nextTaskDeferred;
    private int _autoContinuations;
    private string? _lastFingerprint;

    internal TaskRun? CurrentTaskRun => _taskRun;

    /// <summary>
    /// Sends one user message, then keeps going for as long as the running task list
    /// supplies the next prompt.
    /// </summary>
    internal async Task RunTurnAsync(string prompt, CancellationToken ct)
    {
        for (var next = prompt; next is not null && !ct.IsCancellationRequested;)
        {
            var run = _taskRun;
            try { run?.BeginTurn(); }
            catch (Exception ex) when (IsFileProblem(ex)) { ReportTaskFileProblem(ex); run = null; }

            if (run is null) BeginWorkflowTurn();

            SetState(RunState.Thinking);
            AgentResponse response;
            try { response = await _agent.SendAsync(next, ct).ConfigureAwait(false); }
            finally { if (run is not null) EndTaskTurn(run); }
            if (response.Ok) SetState(RunState.Ready);
            Persist();
            if (run is null)
            {
                next = await AfterWorkflowTurnAsync(response, ct).ConfigureAwait(false);
                continue;
            }

            try { next = await AfterTaskTurnAsync(run, response, ct).ConfigureAwait(false); }
            catch (Exception ex) when (IsFileProblem(ex)) { ReportTaskFileProblem(ex); return; }
        }
    }

    /// <summary>
    /// Sends a typed message. "continue" starts the next task when a list is open with no
    /// task in progress, as after closing Noah early in one; sent as chat, the model would
    /// work outside the list and automatic mode would never take over.
    /// </summary>
    internal Task SubmitMessageAsync(string line, CancellationToken ct)
        => IsResumeRequest(line) && ShouldResumeTaskList()
            ? RunTasksCommandAsync("next", ct)
            : IsResumeRequest(line) && ShouldResumeWorkflow()
                ? ResumeWorkflowAsync(ct)
                : RunTurnAsync(line, ct);

    private static bool IsResumeRequest(string line)
        => line.Trim().TrimEnd('.', '!').ToLowerInvariant()
            is "continue" or "carry on" or "keep going" or "go on" or "go" or "resume" or "next" or "start";

    // Without automatic mode, a conversation left open after a task was the user's choice.
    private bool ShouldResumeTaskList()
    {
        if (_taskRun is not { } run) return false;
        try
        {
            return run.Active is null && run.Next is not null
                && (run.Auto || _agent.Tree.Linearize().Count == 0);
        }
        catch (Exception ex) when (IsFileProblem(ex)) { return false; }
    }

    private async Task RunTasksCommandAsync(string? arg, CancellationToken ct)
    {
        try
        {
            var prompt = await TasksCommandAsync(arg?.Trim() ?? string.Empty, ct).ConfigureAwait(false);
            if (prompt is not null) await RunTurnAsync(prompt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            ReportTaskFileProblem(ex);
        }
    }

    /// <summary>Handles /tasks and returns the prompt to send, if the command starts a task.</summary>
    private async Task<string?> TasksCommandAsync(string arg, CancellationToken ct)
    {
        var word = arg.ToLowerInvariant();
        if (word is "" or "next" or "done" or "stop" or "auto" or "auto on" or "auto off"
            or "commit" or "commit on" or "commit off")
        {
            if (_taskRun is null)
            {
                TaskLine(TerminalTheme.Muted, "No task list is running. Start one with /tasks <file.md> [--auto] [--commit] [--check <command>]");
                return null;
            }
            switch (word)
            {
                case "next":
                    if (_taskRun.Active is { } open)
                        TaskLine(TerminalTheme.Muted, $"Task {open.Id} was still open, so it starts again with a fresh context.");
                    return await StartNextTaskAsync(_taskRun, ct).ConfigureAwait(false);
                case "done":
                    return await CheckActiveTaskAsync(_taskRun, ct).ConfigureAwait(false);
                case "stop":
                    EndTaskRun(_taskRun, clearPane: true);
                    TaskLine(TerminalTheme.Muted, "Task list closed. The conversation is unchanged.");
                    return null;
                case "auto off":
                    _taskRun.Auto = false;
                    _taskRun.Save();
                    TaskLine(TerminalTheme.Mint, "Noah will ask before starting each task.");
                    return null;
                case "auto" or "auto on":
                    _taskRun.Auto = true;
                    _taskRun.Save();
                    TaskLine(TerminalTheme.Mint, "Noah will start each task without asking.");
                    return _taskRun.Active is null
                        ? await StartNextTaskAsync(_taskRun, ct).ConfigureAwait(false)
                        : null;
                case "commit off":
                    _taskRun.Commit = false;
                    _taskRun.Save();
                    TaskLine(TerminalTheme.Mint, "Noah will not commit finished tasks.");
                    return null;
                case "commit" or "commit on":
                    if (!await CanCommitTasksAsync().ConfigureAwait(false)) return null;
                    _taskRun.Commit = true;
                    _taskRun.Save();
                    return null;
                default:
                    PrintTasks(_taskRun);
                    return null;
            }
        }

        if (_businessCentralPosture)
        {
            TaskLine(TerminalTheme.Amber, "This conversation uses the Business Central workflow, which has its own task list. Run /new first.");
            return null;
        }

        var (file, auto, commit, check) = ParseTaskArguments(arg);
        var path = Path.GetFullPath(file, _agent.WorkingDirectory);
        if (!File.Exists(path))
        {
            TaskLine(TerminalTheme.Error, $"File not found: {path}");
            return null;
        }
        var items = TaskFile.Read(path);
        if (items.Count == 0)
        {
            TaskLine(TerminalTheme.Error, $"{file} has no tasks. Write each one as a tick box, such as: - [ ] 1. Add the login page");
            return null;
        }
        if (items.All(item => item.Done))
        {
            TaskLine(TerminalTheme.Mint, $"All {items.Count} tasks in {file} are already complete.");
            return null;
        }

        if (commit && !await CanCommitTasksAsync().ConfigureAwait(false)) return null;
        check ??= await ChooseTaskCheckAsync(ct).ConfigureAwait(false);
        AttachTaskRun(TaskRun.Create(_agent.WorkingDirectory, path, check, auto, commit));
        return await StartNextTaskAsync(_taskRun!, ct).ConfigureAwait(false);
    }

    /// <summary>"file.md [--auto] [--commit] [--check command]"; everything after --check is the command.</summary>
    internal static (string File, bool Auto, bool Commit, string? Check) ParseTaskArguments(string arg)
    {
        string? check = null;
        var checkAt = arg.IndexOf(" --check ", StringComparison.OrdinalIgnoreCase);
        if (checkAt >= 0)
        {
            check = arg[(checkAt + " --check ".Length)..].Trim();
            if (check.Length > 1 && check[0] is '"' or '\'' && check[^1] == check[0]) check = check[1..^1];
            arg = arg[..checkAt];
        }
        var auto = false;
        var commit = false;
        bool TakeFlag(string flag)
        {
            arg = arg.Trim();
            if (arg.EndsWith(" " + flag, StringComparison.OrdinalIgnoreCase)) arg = arg[..^flag.Length];
            else if (arg.StartsWith(flag + " ", StringComparison.OrdinalIgnoreCase)) arg = arg[flag.Length..];
            else return false;
            arg = arg.Trim();
            return true;
        }
        // Flags may come in any order, before or after the file.
        for (var found = true; found;)
        {
            found = false;
            if (TakeFlag("--auto")) found = auto = true;
            if (TakeFlag("--commit")) found = commit = true;
        }
        return (arg.Trim('"', '\''), auto, commit, string.IsNullOrWhiteSpace(check) ? null : check);
    }

    private bool CanAskAboutTasks => _interactive || SelectHandler is not null;

    private async Task<string?> ChooseTaskCheckAsync(CancellationToken ct)
    {
        var suggestion = TaskCheck.Suggest(_agent.WorkingDirectory);
        if (!CanAskAboutTasks) return suggestion;

        var options = new List<string>();
        if (suggestion is not null) options.Add($"Run {suggestion}");
        options.Add("Run another command");
        options.Add("No check: trust the model");
        var choice = await SelectFromComposerAsync(
            "How should Noah check each finished task before ticking it?", options, ct).ConfigureAwait(false);
        if (suggestion is not null && choice == 0) return suggestion;
        return choice == options.Count - 1
            ? null
            : await InputFromComposerAsync("Command that must succeed:", suggestion, ct).ConfigureAwait(false);
    }

    private async Task<string?> AfterTaskTurnAsync(TaskRun run, AgentResponse response, CancellationToken ct)
    {
        if (!ReferenceEquals(run, _taskRun)) return null;

        // Some models tick the box themselves instead of calling task_complete.
        if (run.RestoreMarks() && response.Ok)
        {
            run.ResumeClock();
            await RunTaskCheckAsync(run, response.Text, ct).ConfigureAwait(false);
        }
        ShowTaskPane(run);

        if (run.JustCompleted is { } completed)
        {
            TaskLine(TerminalTheme.Mint, $"\u2713 Task {completed.Id} complete{TimeTaken(run, completed)}"
                + (run.Check is null ? " (no check was run)" : $" \u00b7 {run.Check} passed"));
            ShowModelSpeed();
            await CommitTaskAsync(run, completed).ConfigureAwait(false);
            return await OfferNextTaskAsync(run, ct).ConfigureAwait(false);
        }

        if (run.Active is not { } active)
        {
            if (_nextTaskDeferred) return await OfferNextTaskAsync(run, ct).ConfigureAwait(false);
            if (run.Auto && run.Next is { } waiting)
                TaskLine(TerminalTheme.Amber, $"No task is in progress, so automatic mode is waiting. Type continue to start task {waiting.Id}.");
            return null;
        }

        const string hint = "Reply to carry on, or use /tasks done to run the check yourself.";
        if (!response.Ok)
        {
            TaskLine(TerminalTheme.Amber, $"Task {active.Id} is paused. {hint}");
            return null;
        }
        if (!run.Auto || HasQueuedInput)
        {
            TaskLine(TerminalTheme.Muted, $"Task {active.Id} is still open. {hint}");
            return null;
        }

        var fingerprint = TaskRun.Fingerprint(_agent.WorkingDirectory);
        var reason = run.FailedChecks >= TaskRun.MaxFailedChecks ? "its check keeps failing"
            : fingerprint == _lastFingerprint ? "nothing is changing"
            : _autoContinuations >= MaxAutoContinuations ? "it is taking too many turns"
            : null;
        if (reason is not null)
        {
            TaskLine(TerminalTheme.Amber, $"Stopped at task {active.Id} because {reason}. {hint}");
            _autoContinuations = 0;
            _lastFingerprint = null;
            return null;
        }
        _lastFingerprint = fingerprint;
        _autoContinuations++;
        return run.BuildContinuePrompt();
    }

    private bool HasQueuedInput => _interactive && _lines.Reader.Count > 0;

    /// <summary>Runs the check for the user rather than the model, and moves on when it passes.</summary>
    private async Task<string?> CheckActiveTaskAsync(TaskRun run, CancellationToken ct)
    {
        if (run.Active is null)
        {
            TaskLine(TerminalTheme.Muted, "No task is in progress. Use /tasks next to start one.");
            return null;
        }
        run.BeginTurn();
        var summary = _agent.Tree.Linearize()
            .LastOrDefault(message => message.Role == MessageRole.Assistant && !string.IsNullOrWhiteSpace(message.Content))
            ?.Content;
        if (!await RunTaskCheckAsync(run, summary, ct).ConfigureAwait(false)) return null;
        ShowTaskPane(run);
        TaskLine(TerminalTheme.Mint, $"\u2713 Task {run.JustCompleted!.Id} complete{TimeTaken(run, run.JustCompleted)}");
        await CommitTaskAsync(run, run.JustCompleted).ConfigureAwait(false);
        return await OfferNextTaskAsync(run, ct).ConfigureAwait(false);
    }

    private async Task<bool> RunTaskCheckAsync(TaskRun run, string? summary, CancellationToken ct)
    {
        SetState(RunState.Running, run.Check is null ? "Completing the task" : $"Checking the task \u00b7 {run.Check}");
        TaskCompletion completion;
        try { completion = await run.CompleteAsync(summary, ct).ConfigureAwait(false); }
        finally { EndTaskTurn(run); }
        SetState(RunState.Ready);
        if (!completion.Completed)
        {
            _renderer.WriteLine(string.Empty);
            WriteBody(completion.Message);
        }
        return completion.Completed;
    }

    /// <summary>Explains what committing will do, or why it cannot be used here.</summary>
    private async Task<bool> CanCommitTasksAsync()
    {
        if (await TaskCommit.CountChangesAsync(_agent.WorkingDirectory).ConfigureAwait(false) is not { } changes)
        {
            TaskLine(TerminalTheme.Error, "Finished tasks can only be committed in a git repository. Run git init and make a first commit, then try again.");
            return false;
        }
        TaskLine(TerminalTheme.Mint, "Noah will commit each finished task on this computer. It never pushes.");
        if (changes > 0)
            TaskLine(TerminalTheme.Amber, $"The next commit will also include {changes} change{(changes == 1 ? "" : "s")} already waiting in this folder.");
        return true;
    }

    // A failed commit is reported but does not stop the run: the work itself is done and checked.
    private async Task CommitTaskAsync(TaskRun run, TaskItem task)
    {
        if (!run.Commit) return;
        SetState(RunState.Running, "Committing the task");
        var summary = run.Notes.LastOrDefault(note => note.Id == task.Id)?.Summary;
        var result = await TaskCommit.RunAsync(_agent.WorkingDirectory, task, summary).ConfigureAwait(false);
        SetState(RunState.Ready);
        TaskLine(result.Outcome == TaskCommitOutcome.Failed ? TerminalTheme.Amber : TerminalTheme.Muted, result.Outcome switch
        {
            TaskCommitOutcome.Committed => $"Committed task {task.Id} as {result.Detail}",
            TaskCommitOutcome.NothingToCommit => $"Task {task.Id} has no changes left to commit",
            _ => $"Task {task.Id} is complete but was not committed: {result.Detail}",
        });
    }

    private async Task<string?> OfferNextTaskAsync(TaskRun run, CancellationToken ct)
    {
        _nextTaskDeferred = false;
        if (run.Next is not { } next)
        {
            TaskLine(TerminalTheme.Mint, $"All {run.Items.Count} tasks in {run.File} are complete{(run.TotalTime is { } total ? $" in {FormatDuration(total)}" : "")}.");
            EndTaskRun(run, clearPane: false);
            _clock.Stop();
            _input.RefreshBanner();
            return null;
        }

        // A message typed while the task ran belongs to this conversation, so answer it first.
        if (HasQueuedInput)
        {
            _nextTaskDeferred = true;
            return null;
        }
        if (run.Auto) return await StartNextTaskAsync(run, ct).ConfigureAwait(false);
        if (CanAskAboutTasks)
        {
            var choice = await SelectFromComposerAsync(
                $"Next is task {next.Id}: {next.Title}",
                [$"Start task {next.Id} with a fresh context", "Stay in this conversation"],
                ct).ConfigureAwait(false);
            if (choice == 0 && !ct.IsCancellationRequested)
                return await StartNextTaskAsync(run, ct).ConfigureAwait(false);
        }
        TaskLine(TerminalTheme.Muted, $"Use /tasks next to start task {next.Id} with a fresh context.");
        return null;
    }

    /// <summary>Clears the context, then returns the opening prompt for the first unfinished task.</summary>
    private async Task<string?> StartNextTaskAsync(TaskRun run, CancellationToken ct)
    {
        _nextTaskDeferred = false;
        if (run.Next is not { } next) return await OfferNextTaskAsync(run, ct).ConfigureAwait(false);
        if (!await StartNewSessionAsync(ct).ConfigureAwait(false)) return null;

        run.Begin(next);
        _autoContinuations = 0;
        _lastFingerprint = null;
        ShowTaskPane(run);
        return run.BuildPrompt(next);
    }

    private void AttachTaskRun(TaskRun run)
    {
        _taskRun = run;
        _nextTaskDeferred = false;
        _agent.Tools.Register(new TaskCompleteTool(run));
        if (!_taskHookRegistered)
        {
            _agent.Hooks.OnToolCall((args, ct) => _taskRun is { } current
                ? current.BlockAfterCompletionAsync(args, ct)
                : Task.FromResult(args));
            _agent.Hooks.OnToolCall((args, ct) => _taskRun is { } current
                ? current.NoteCheckStartedAsync(args, ct)
                : Task.FromResult(args));
            // Before the hooks below, which add to the result.
            _agent.Hooks.OnToolResult((args, ct) => _taskRun is { } current
                ? current.NoteCheckPassedAsync(args, ct)
                : Task.FromResult(args));
            _agent.Hooks.OnToolResult((args, ct) => _taskRun is { } current
                ? current.NudgeWhenIdleAsync(args, ct)
                : Task.FromResult(args));
            _agent.Hooks.OnToolResult((args, ct) => _taskRun is { } current
                ? current.NoteRepeatedFailureAsync(args, ct)
                : Task.FromResult(args));
            _taskHookRegistered = true;
        }
        ShowTaskPane(run);
    }

    private void EndTaskRun(TaskRun run, bool clearPane)
    {
        run.Stop();
        _taskRun = null;
        _nextTaskDeferred = false;
        _agent.Tools.Unregister(TaskCompleteTool.Name);
        if (clearPane) _input.SetTasks(Array.Empty<TaskPaneItem>());
    }

    /// <summary>Reopens the list that was running when Noah last closed.</summary>
    internal void RestoreTaskRun()
    {
        try
        {
            if (TaskRun.Restore(_agent.WorkingDirectory) is not { } run) return;
            // Without its conversation, an unfinished task has to start again.
            if (_agent.Tree.Linearize().Count == 0) run.ClearActive();
            AttachTaskRun(run);
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            // An unreadable list must not prevent Noah from starting.
        }
    }

    private void AnnounceRestoredTaskRun()
    {
        if (_taskRun is not { } run) return;
        try
        {
            if (run.Active is { } active)
                TaskLine(TerminalTheme.Mint, $"Task {active.Id} from {run.File} is still open. Reply to carry on, or use /tasks done.");
            else if (run.Next is { } next)
                TaskLine(TerminalTheme.Mint, $"Task list {run.File} is open. Type continue to start task {next.Id}, or /tasks stop to close it.");
        }
        catch (Exception ex) when (IsFileProblem(ex)) { ReportTaskFileProblem(ex); }
    }

    private void ShowTaskPane(TaskRun run)
    {
        var active = run.ActiveKey;
        _input.SetTasks(run.Items.Select((item, index) => new TaskPaneItem(
            index + 1,
            Escape(item.Title),
            item.Done ? "complete" : item.Key == active ? "in_progress" : "pending",
            item.Id,
            item.Done && run.TimeSpent(item) is { } spent ? FormatDuration(spent) : null)).ToArray());
    }

    private static string TimeTaken(TaskRun run, TaskItem task)
        => run.TimeSpent(task) is { } spent ? $" in {FormatDuration(spent)}" : string.Empty;

    // A time that cannot be saved must not end the turn or hide its result.
    private void EndTaskTurn(TaskRun run)
    {
        try { run.EndTurn(); }
        catch (Exception ex) when (IsFileProblem(ex)) { ReportTaskFileProblem(ex); }
    }

    /// <summary>Shows whether a slow task was down to a lot of work or a slow model.</summary>
    private void ShowModelSpeed()
    {
        if (ModelSpeed.Of(_agent.Tree.Linearize()) is not { } speed) return;
        TaskLine(TerminalTheme.Muted, $"The model wrote {speed.Written:N0} tokens{Rate(speed.WrittenPerSecond)} and read {speed.Read:N0}{Rate(speed.ReadPerSecond)}.");

        static string Rate(double? perSecond) => perSecond is { } rate ? $" at {rate:0} a second" : string.Empty;
    }

    private void PrintTasks(TaskRun run)
    {
        var items = run.Items;
        TaskLine(TerminalTheme.Teal, $"{run.File} \u00b7 {items.Count(item => item.Done)}/{items.Count} complete");
        TaskLine(TerminalTheme.Muted, $"check: {run.Check ?? "none"} \u00b7 {(run.Auto ? "starts each task without asking" : "asks before each task")}{(run.Commit ? " \u00b7 commits each task" : "")}");
        foreach (var item in items)
        {
            var (marker, color) = item.Done ? ("\u2713", TerminalTheme.Mint)
                : item.Key == run.ActiveKey ? ("\u25cf", TerminalTheme.Amber)
                : ("\u25cb", TerminalTheme.Muted);
            TaskLine(color, $"{marker} {item.Id} {item.Title}{(item.Done && run.TimeSpent(item) is { } spent ? $" \u00b7 {FormatDuration(spent)}" : "")}");
        }
        TaskLine(TerminalTheme.Muted, "/tasks next \u00b7 /tasks done \u00b7 /tasks auto [off] \u00b7 /tasks commit [off] \u00b7 /tasks stop");
    }

    private void TaskLine(string color, string text)
        => _renderer.WriteLine($"{color}{Escape(text)}{TerminalTheme.Reset}");

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private void ReportTaskFileProblem(Exception ex)
        => TaskLine(TerminalTheme.Error, $"The task list could not be read: {ex.Message}");
}

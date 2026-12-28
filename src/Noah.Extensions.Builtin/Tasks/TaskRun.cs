using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin.Tasks;

/// <summary>What a finished task leaves for the ones after it.</summary>
public sealed record TaskNote(string Id, string Title, string Summary);

/// <summary>The part of a run that survives a restart. Times are working seconds by task key.</summary>
public sealed record TaskRunState(
    string File,
    string? Check,
    bool Auto,
    bool Running,
    string? ActiveKey,
    IReadOnlyList<TaskNote> Notes,
    bool Commit = false,
    IReadOnlyDictionary<string, double>? Times = null);

public sealed record TaskCompletion(bool Completed, string Message);

/// <summary>
/// Works through the tasks in a Markdown file. The host owns every state change:
/// the model can only ask for the active task to be completed, the check decides,
/// and boxes ticked any other way during a turn are put back.
/// </summary>
public sealed partial class TaskRun
{
    public const string StatePath = ".noah/tasks.json";
    public const int MaxFailedChecks = 5;
    /// <summary>Tool calls without a file change before the model is told to start writing.</summary>
    public const int IdleCallsBeforeNudge = 20;
    private const int IdleCallsBetweenNudges = 10;
    private const int MaxSummaryLength = 1_500;
    private const int MaxHandoverLength = 4_000;

    private readonly string _workingDirectory;
    private readonly List<TaskNote> _notes;
    private readonly Dictionary<string, double> _times;
    private readonly TimeProvider _clock;
    private long? _timedFrom;
    private Dictionary<string, bool> _marksBeforeTurn = new(StringComparer.Ordinal);
    private string? _idleFingerprint;
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private string? _checkingFiles;
    private string? _checkedFiles;

    private TaskRun(string workingDirectory, TaskRunState state, TimeProvider? clock)
    {
        _clock = clock ?? TimeProvider.System;
        _workingDirectory = workingDirectory;
        File = state.File;
        Check = state.Check;
        Auto = state.Auto;
        Commit = state.Commit;
        ActiveKey = state.ActiveKey;
        _notes = state.Notes?.ToList() ?? new List<TaskNote>();
        _times = new(state.Times ?? new Dictionary<string, double>(), StringComparer.Ordinal);
    }

    /// <summary>The task file, relative to the working directory where possible.</summary>
    public string File { get; }

    public string? Check { get; }

    public bool Auto { get; set; }

    /// <summary>Whether each finished task is committed to git.</summary>
    public bool Commit { get; set; }

    public string? ActiveKey { get; private set; }

    /// <summary>Checks that have failed since the active task began.</summary>
    public int FailedChecks { get; private set; }

    /// <summary>Tool calls in the active task since a project file was last seen to change.</summary>
    public int IdleCalls { get; private set; }

    /// <summary>The task completed during the current turn, if any.</summary>
    public TaskItem? JustCompleted { get; private set; }

    public IReadOnlyList<TaskNote> Notes => _notes;

    private string FullPath => Path.GetFullPath(File, _workingDirectory);

    public IReadOnlyList<TaskItem> Items => TaskFile.Read(FullPath);

    public TaskItem? Active => ActiveKey is null ? null : Items.FirstOrDefault(item => item.Key == ActiveKey);

    public TaskItem? Next => Items.FirstOrDefault(item => !item.Done);

    /// <summary>Starts a run, keeping handover notes from an earlier run of the same file.</summary>
    public static TaskRun Create(string workingDirectory, string file, string? check, bool auto, bool commit = false,
        TimeProvider? clock = null)
    {
        var fullPath = Path.GetFullPath(file, workingDirectory);
        var relative = Path.GetRelativePath(workingDirectory, fullPath).Replace('\\', '/');
        var earlier = ReadState(workingDirectory);
        if (earlier?.File != relative) earlier = null;
        var run = new TaskRun(workingDirectory, new TaskRunState(
            relative, string.IsNullOrWhiteSpace(check) ? null : check.Trim(), auto, true, null, earlier?.Notes ?? [], commit, earlier?.Times), clock);
        run.Save();
        return run;
    }

    /// <summary>The run left open when Noah last closed, or null.</summary>
    public static TaskRun? Restore(string workingDirectory, TimeProvider? clock = null)
    {
        var state = ReadState(workingDirectory);
        return state is { Running: true } && System.IO.File.Exists(Path.GetFullPath(state.File, workingDirectory))
            ? new TaskRun(workingDirectory, state, clock)
            : null;
    }

    /// <summary>Time spent on every task together, or null when any of them has no recorded time.</summary>
    public TimeSpan? TotalTime
        => Items.Select(TimeSpent).Aggregate((TimeSpan?)TimeSpan.Zero, (total, spent) => total + spent);

    /// <summary>
    /// How long Noah has worked on a task, or null when that was never measured. Time spent
    /// waiting for the user between turns, or with Noah closed, is not counted.
    /// </summary>
    public TimeSpan? TimeSpent(TaskItem item)
        => _times.TryGetValue(item.Key, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>Counts time again for work done after the model's turn, such as a check.</summary>
    public void ResumeClock() => _timedFrom ??= _clock.GetTimestamp();

    /// <summary>Stops the active task's clock at the end of a turn.</summary>
    public void EndTurn()
    {
        if (_timedFrom is null) return;
        AddTime();
        _timedFrom = null;
        if (ActiveKey is not null) Save();
    }

    private void AddTime()
    {
        if (_timedFrom is not { } from) return;
        _timedFrom = _clock.GetTimestamp();
        if (ActiveKey is not null)
            _times[ActiveKey] = _times.GetValueOrDefault(ActiveKey) + _clock.GetElapsedTime(from).TotalSeconds;
    }

    public void Begin(TaskItem item)
    {
        // A task that was finished and is being done again is timed afresh; a restarted one carries on.
        if (_notes.RemoveAll(note => note.Id == item.Id) > 0) _times.Remove(item.Key);
        ActiveKey = item.Key;
        FailedChecks = 0;
        IdleCalls = 0;
        _idleFingerprint = null;
        _failures.Clear();
        _checkingFiles = _checkedFiles = null;
        JustCompleted = null;
        Save();
    }

    /// <summary>Leaves the active task unfinished, for example when its conversation is cleared.</summary>
    public void ClearActive()
    {
        if (ActiveKey is null) return;
        ActiveKey = null;
        Save();
    }

    public void Stop()
    {
        ActiveKey = null;
        Save(running: false);
    }

    public void Save() => Save(running: true);

    /// <summary>Remembers the ticks, so any the model changes during the turn can be put back.</summary>
    public void BeginTurn()
    {
        JustCompleted = null;
        _timedFrom = _clock.GetTimestamp();
        _marksBeforeTurn = Items.ToDictionary(item => item.Key, item => item.Done, StringComparer.Ordinal);
    }

    /// <summary>
    /// Puts back ticks changed outside <see cref="CompleteAsync"/>. Returns true when the
    /// active task was one of them, which means the model believes it is finished.
    /// </summary>
    public bool RestoreMarks()
    {
        var activeWasTicked = false;
        foreach (var item in Items)
        {
            if (!_marksBeforeTurn.TryGetValue(item.Key, out var before) || before == item.Done) continue;
            if (item.Key == ActiveKey && item.Done) activeWasTicked = true;
            TaskFile.SetDone(FullPath, item.Key, before);
        }
        return activeWasTicked;
    }

    /// <summary>
    /// Runs the check and ticks the task if it passes. With <paramref name="reusePassedCheck"/>,
    /// a check the model has just run is not repeated while the project is exactly as it was then.
    /// </summary>
    public async Task<TaskCompletion> CompleteAsync(string? summary, CancellationToken ct, bool reusePassedCheck = false)
    {
        if (JustCompleted is not null)
            return new(false, $"Task {JustCompleted.Id} is already complete. Stop here; Noah starts the next task.");
        var task = Active;
        if (task is null)
            return new(false, ActiveKey is null
                ? "No task is active."
                : $"The active task is no longer in {File}. Put its line back, then try again.");

        if (Check is not null && !(reusePassedCheck && _checkedFiles is not null && _checkedFiles == TryFingerprint()))
        {
            var result = await TaskCheck.RunAsync(Check, _workingDirectory, ct).ConfigureAwait(false);
            if (!result.Passed)
            {
                FailedChecks++;
                var advice = FailedChecks >= MaxFailedChecks
                    ? $"This check has now failed {FailedChecks} times. Stop and explain to the user what you tried."
                    : "Fix the cause, then complete the task again.";
                return new(false, $"Task {task.Id} is still open because `{Check}` failed. {advice}\n\n{result.Output}{RepeatedFailureAdvice(result.Output)}");
            }
        }

        RestoreMarks();
        if (!TaskFile.SetDone(FullPath, task.Key, done: true))
            return new(false, $"Task {task.Id} is no longer in {File}. Put its line back, then try again.");

        // The next turn's baseline, and any later RestoreMarks this turn, must keep this tick.
        _marksBeforeTurn[task.Key] = true;
        _notes.RemoveAll(note => note.Id == task.Id);
        _notes.Add(new TaskNote(task.Id, task.Title, Limit(summary?.Trim() ?? string.Empty, MaxSummaryLength)));
        AddTime();
        ActiveKey = null;
        JustCompleted = task;
        Save();
        var passed = Check is null ? string.Empty : $" `{Check}` passed.";
        return new(true, $"Task {task.Id} is complete.{passed} Its box is ticked.");
    }

    /// <summary>The first message of a task's fresh conversation.</summary>
    public string BuildPrompt(TaskItem task)
    {
        var check = Check is null
            ? "Test your work in whatever way suits the project."
            : $"Noah then runs `{Check}`, and the task stays open until that passes.";
        // A model that opens the file at its task's line never sees rules written at the top.
        var rules = TaskFile.ReadRules(FullPath);
        var start = rules.Length == 0
            ? $"Read {File} and follow any rules in it, then read the existing code this task touches."
            : $"Follow the rules above. Read the parts of {File} this task depends on, then the existing code it touches.";
        if (rules.Length > 0) rules = $"\n\nRules from {File}:\n{rules}";
        var prompt = new StringBuilder($"""
            Do task {task.Id} in {File} (line {task.Line}), and only that task:

            {task.Text}{rules}

            1. {start}
               Part of the task may already be done, so check before writing.
            2. Do the work, including its tests. Your context is limited and what you read early is condensed
               later, so work in small pieces: read only what the next file needs, write it, then move on.
            3. When it is finished, call task_complete with a short summary of what you built and anything
               later tasks need to know. {check}
               Noah ticks the task's box, so do not tick it yourself.

            If you cannot finish, stop and explain what is in the way.
            """);
        var handover = Handover();
        if (handover.Length > 0)
            prompt.Append("\n\nNotes from finished tasks:\n").Append(handover);
        return prompt.ToString();
    }

    public string BuildContinuePrompt()
        => $"Task {Active?.Id} in {File} is still open. If it is finished, call task_complete. Otherwise carry on with it."
            + (IdleCalls >= IdleCallsBeforeNudge
                ? $" Your last {IdleCalls} tool calls changed no files, so do not survey the project again. " +
                  "Choose the smallest file still missing, read at most three files it depends on, and write it."
                : string.Empty);

    /// <summary>
    /// Tells a model that keeps reading to start writing. Once a project outgrows a small
    /// context, reading it all before writing never ends: early files are condensed away,
    /// so the model reads them again.
    /// </summary>
    public Task<ToolResultArgs> NudgeWhenIdleAsync(ToolResultArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ActiveKey is null || JustCompleted is not null) return Task.FromResult(args);
        try
        {
            _idleFingerprint ??= Fingerprint(_workingDirectory);
            IdleCalls++;
            if (IdleCalls < IdleCallsBeforeNudge
                || (IdleCalls - IdleCallsBeforeNudge) % IdleCallsBetweenNudges != 0)
                return Task.FromResult(args);

            // Comparing files, not tool names, also notices changes made through the shell.
            var fingerprint = Fingerprint(_workingDirectory);
            if (fingerprint != _idleFingerprint)
            {
                _idleFingerprint = fingerprint;
                IdleCalls = 0;
                return Task.FromResult(args);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(args);
        }

        args.ResultText += $"\n\n[Noah: {IdleCalls} tool calls in this task without changing a file. Your context is limited, " +
            "so reading more pushes out what you already know. If the task is finished, call task_complete. " +
            "Otherwise write the next file now, starting with the smallest missing piece, and read only what that one file needs.]";
        return Task.FromResult(args);
    }

    /// <summary>
    /// Tells a model whose command fails the way it did before that its fix did not work. Left
    /// alone, a small model can alternate between the same few wrong answers.
    /// </summary>
    public Task<ToolResultArgs> NoteRepeatedFailureAsync(ToolResultArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ActiveKey is not null && args.ToolName == "shell_exec"
            && args.ResultText.StartsWith("exit code ", StringComparison.Ordinal)
            && !args.ResultText.StartsWith("exit code 0\n", StringComparison.Ordinal))
            args.ResultText += RepeatedFailureAdvice(args.ResultText);
        return Task.FromResult(args);
    }

    /// <summary>Remembers the state of the project when the model runs the task's own check.</summary>
    public Task<ToolCallArgs> NoteCheckStartedAsync(ToolCallArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _checkingFiles = ActiveKey is not null && args.ToolName == "shell_exec" && RunsCheck(args.Arguments)
            ? TryFingerprint()
            : null;
        return Task.FromResult(args);
    }

    /// <summary>Remembers that the check passed, unless it or something else changed files meanwhile.</summary>
    public Task<ToolResultArgs> NoteCheckPassedAsync(ToolResultArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_checkingFiles is not { } before) return Task.FromResult(args);
        _checkingFiles = null;
        var passed = args.ToolName == "shell_exec" && !args.IsError
            && (args.ResultText == "exit code 0" || args.ResultText.StartsWith("exit code 0\n", StringComparison.Ordinal));
        _checkedFiles = passed && before == TryFingerprint() ? before : null;
        return Task.FromResult(args);
    }

    /// <summary>
    /// Whether a command is exactly the check, run where Noah would run it. Shortened output is
    /// allowed only on macOS, whose shell is sure to report the check's exit code and not tail's.
    /// </summary>
    private bool RunsCheck(JsonElement arguments)
    {
        if (Check is null || ToolSchemaBuilder.GetOptional(arguments, "command") is not { } command) return false;
        var match = CheckCommandRegex().Match(command.Trim());
        if (match.Groups["check"].Value != Check) return false;
        if (match.Groups["tail"].Success && (!OperatingSystem.IsMacOS() || ShellCommand.ForSh(command) == command)) return false;
        return IsHere(ToolSchemaBuilder.GetOptional(arguments, "cwd")) && IsHere(match.Groups["cd"].Value.Trim('"', '\''));

        bool IsHere(string? path) => string.IsNullOrWhiteSpace(path)
            || Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, _workingDirectory))
                == Path.TrimEndingDirectorySeparator(Path.GetFullPath(_workingDirectory));
    }

    [GeneratedRegex("""^(?:cd\s+(?<cd>"[^"]+"|'[^']+'|[^\s;&|]+)\s*&&\s*)?(?<check>.+?)(?:\s+2>&1)?(?<tail>\s*\|\s*tail(?:\s+-(?:n\s*)?\d+)?)?$""")]
    private static partial Regex CheckCommandRegex();

    private string? TryFingerprint()
    {
        try { return Fingerprint(_workingDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private string RepeatedFailureAdvice(string output)
    {
        // The first line is the exit code. Positions and times differ between identical failures.
        var lines = output.ReplaceLineEndings("\n").Split('\n').Skip(1)
            .Select(line => VaryingRegex().Replace(line, "").Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("[Noah:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var failure = string.Join('\n', lines);
        // Without output, such as from a search that finds nothing, there is nothing to compare.
        if (failure.Length == 0) return string.Empty;

        var times = _failures[failure] = _failures.GetValueOrDefault(failure) + 1;
        return times switch
        {
            1 => string.Empty,
            2 => "\n\n[Noah: this is the same failure as an earlier attempt in this task, so that fix did not work. " +
                 "Before editing again, read the message word for word and find the cause. Check exact spelling, and look for a working example in the project.]",
            _ => $"\n\n[Noah: this same failure has now happened {times} times in this task. Stop changing the same lines. " +
                 "Undo the attempts that did not help, then try a different and simpler approach.]",
        };
    }

    [GeneratedRegex(@"\(\d+,\d+\)|:line \d+|\b\d+(?:[.:]\d+)*\s?(?:ms|s|sec|seconds)\b|\b\d+:\d+(?::\d+)?(?:\.\d+)?|(?<=localhost):\d+|(?<=127\.0\.0\.1):\d+")]
    private static partial Regex VaryingRegex();

    /// <summary>Stops the model running on into the next task inside the finished task's context.</summary>
    public Task<ToolCallArgs> BlockAfterCompletionAsync(ToolCallArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (JustCompleted is null || args.ToolName == TaskCompleteTool.Name) return Task.FromResult(args);
        var payload = NoahJson.Serialize(new
        {
            tool = args.ToolName,
            reason = $"Task {JustCompleted.Id} is complete. Stop here with a short summary; Noah starts the next task.",
        });
        return Task.FromResult(new ToolCallArgs("guard_blocked", NoahJson.Parse(payload), args.Services));
    }

    /// <summary>A value that changes whenever project files do; build output and Noah's own files are ignored.</summary>
    public static string Fingerprint(string root)
    {
        var text = new StringBuilder();
        void Visit(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
            {
                if (entry is DirectoryInfo child)
                {
                    if (child.LinkTarget is null
                        && child.Name is not (".git" or ".noah" or ".irl" or "bin" or "obj" or "node_modules" or ".vs"))
                        Visit(child);
                }
                else if (entry is FileInfo file)
                    text.Append(file.FullName).Append('\0').Append(file.Length).Append('\0')
                        .Append(file.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        Visit(new DirectoryInfo(root));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Newest notes first in priority, oldest first in order, within a fixed budget.</summary>
    private string Handover()
    {
        var kept = new List<string>();
        var length = 0;
        for (var index = _notes.Count - 1; index >= 0; index--)
        {
            var note = _notes[index];
            if (note.Summary.Length == 0) continue;
            var line = $"- {note.Id}: {note.Summary.ReplaceLineEndings(" ")}";
            if (length + line.Length > MaxHandoverLength) break;
            length += line.Length;
            kept.Insert(0, line);
        }
        return string.Join('\n', kept);
    }

    private void Save(bool running)
    {
        var path = Path.Combine(_workingDirectory, StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written beside and moved into place, so an interrupted save keeps the previous list.
        System.IO.File.WriteAllText(path + ".tmp", NoahJson.Serialize(
            new TaskRunState(File, Check, Auto, running, ActiveKey, _notes, Commit, _times)));
        System.IO.File.Move(path + ".tmp", path, overwrite: true);
    }

    private static TaskRunState? ReadState(string workingDirectory)
    {
        var path = Path.Combine(workingDirectory, StatePath);
        try
        {
            return System.IO.File.Exists(path)
                ? NoahJson.Deserialize<TaskRunState>(System.IO.File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Limit(string value, int length)
        => value.Length <= length ? value : value[..length] + "\u2026";
}

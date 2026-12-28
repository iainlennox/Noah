using System.ComponentModel;
using System.Diagnostics;

namespace Noah.Extensions.Builtin.Tasks;

public enum TaskCommitOutcome { Committed, NothingToCommit, Failed }

/// <summary>What happened, with the short commit id or git's explanation.</summary>
public sealed record TaskCommitResult(TaskCommitOutcome Outcome, string Detail);

/// <summary>
/// Commits the working directory after a finished task, so each one can be undone
/// separately. Local only: it never pushes, and the project's git hooks still run.
/// </summary>
public static class TaskCommit
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>Everything below the working directory except Noah's own state.</summary>
    private static async Task<string[]> PathsAsync(string directory)
    {
        List<string> paths = ["--", "."];
        foreach (var folder in new[] { ".noah", ".irl" })
        {
            // git add fails when told to exclude a folder that is already ignored.
            var ignored = await GitAsync(directory, ["check-ignore", "--quiet", folder]).ConfigureAwait(false);
            if (ignored.ExitCode != 0) paths.Add($":(exclude){folder}");
        }
        return [.. paths];
    }

    /// <summary>Files that differ from the last commit, or null when this is not a git repository.</summary>
    public static async Task<int?> CountChangesAsync(string directory)
    {
        var status = await GitAsync(directory, ["status", "--porcelain", .. await PathsAsync(directory).ConfigureAwait(false)]).ConfigureAwait(false);
        return status.ExitCode == 0
            ? status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
            : null;
    }

    public static async Task<TaskCommitResult> RunAsync(string directory, TaskItem task, string? summary)
    {
        var changes = await CountChangesAsync(directory).ConfigureAwait(false);
        if (changes is null) return new(TaskCommitOutcome.Failed, "this folder is not in a git repository");
        if (changes == 0) return new(TaskCommitOutcome.NothingToCommit, string.Empty);

        var paths = await PathsAsync(directory).ConfigureAwait(false);
        // Untracked files have to be staged; ignored ones stay out.
        var add = await GitAsync(directory, ["add", "-A", .. paths]).ConfigureAwait(false);
        if (add.ExitCode != 0) return Failure(add);

        var subject = $"Task {task.Id}: {task.Title}";
        List<string> commit = ["commit", "--quiet", "-m", subject.Length <= 100 ? subject : subject[..99] + "\u2026"];
        if (!string.IsNullOrWhiteSpace(summary)) commit.AddRange(["-m", summary.Trim()]);
        // Naming the paths leaves anything staged elsewhere in the repository alone.
        var committed = await GitAsync(directory, [.. commit, .. paths]).ConfigureAwait(false);
        if (committed.ExitCode != 0) return Failure(committed);

        var id = await GitAsync(directory, ["rev-parse", "--short", "HEAD"]).ConfigureAwait(false);
        return new(TaskCommitOutcome.Committed, id.Output.Trim());
    }

    private static TaskCommitResult Failure((int ExitCode, string Output, string Error) git)
    {
        var detail = string.IsNullOrWhiteSpace(git.Error) ? git.Output.Trim() : git.Error.Trim();
        if (detail.Length > 500) detail = detail[..500] + "\u2026";
        return new(TaskCommitOutcome.Failed, detail.Length > 0 ? detail : $"git exited with code {git.ExitCode}");
    }

    private static async Task<(int ExitCode, string Output, string Error)> GitAsync(string directory, string[] arguments)
    {
        var start = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // An unattended run cannot answer a prompt.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_EDITOR"] = "true";

        using var process = new Process { StartInfo = start };
        using var limit = new CancellationTokenSource(Timeout);
        try
        {
            process.Start();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (-1, string.Empty, $"git {arguments[0]} did not finish within {Timeout.TotalMinutes:0} minutes");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return (-1, string.Empty, ex.Message);
        }
    }
}

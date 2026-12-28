namespace Noah.Extensions.BusinessCentral;

/// <summary>How the workflow moves from one implementation task to the next.</summary>
public sealed record BusinessCentralTaskOptions
{
    /// <summary>Start each task in a new conversation. Applies to the terminal interface; Ralph always does.</summary>
    public bool FreshContext { get; init; } = true;

    /// <summary>Commit the work branch after each completed task.</summary>
    public bool Commit { get; init; } = true;
}

internal sealed record AlTaskCommit(bool Committed, string? Revision = null, string? Message = null);

/// <summary>
/// Commits the workflow's own branch after a completed task. The tree was clean when the
/// branch was created, so everything that differs belongs to this workflow. Never pushes.
/// </summary>
internal sealed class AlTaskCommitter(IAlGitRunner git, BusinessCentralTaskOptions options)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    // Noah's state, downloaded symbols and compiled packages are not source.
    private static readonly string[] Paths =
    [
        "--", ".",
        ":(exclude,glob)**/.noah/**", ":(exclude,glob)**/.irl/**",
        ":(exclude,glob)**/.alpackages/**", ":(exclude,glob)**/*.app",
    ];

    /// <summary>Returns null when commits are turned off.</summary>
    public async Task<AlTaskCommit?> CommitAsync(string workingDirectory, string subject, string? body)
    {
        if (!options.Commit) return null;

        // The task is already recorded as complete, so finish the commit even if the turn is cancelled.
        using var limit = new CancellationTokenSource(Timeout);
        try
        {
            var root = await git.RunAsync(workingDirectory, ["rev-parse", "--show-toplevel"], limit.Token).ConfigureAwait(false);
            if (!root.Ok) return Failed(root);
            var status = await git.RunAsync(root.Output, ["status", "--porcelain", .. Paths], limit.Token).ConfigureAwait(false);
            if (!status.Ok) return Failed(status);
            if (string.IsNullOrWhiteSpace(status.Output)) return new(false, Message: "There were no changes to commit.");

            var staged = await git.RunAsync(root.Output, ["add", "-A", .. Paths], limit.Token).ConfigureAwait(false);
            if (!staged.Ok) return Failed(staged);

            List<string> commit = ["commit", "--quiet", "-m", subject.Length <= 100 ? subject : subject[..99] + "\u2026"];
            if (!string.IsNullOrWhiteSpace(body)) commit.AddRange(["-m", body.Trim()]);
            var committed = await git.RunAsync(root.Output, [.. commit, .. Paths], limit.Token).ConfigureAwait(false);
            if (!committed.Ok) return Failed(committed);

            var revision = await git.RunAsync(root.Output, ["rev-parse", "--short", "HEAD"], limit.Token).ConfigureAwait(false);
            return new(true, revision.Output.Trim());
        }
        catch (OperationCanceledException)
        {
            return new(false, Message: $"Not committed: git did not finish within {Timeout.TotalMinutes:0} minutes.");
        }
    }

    private static AlTaskCommit Failed(AlGitCommandResult result)
        => new(false, Message: "Not committed: " + (result.Error.Length <= 500 ? result.Error : result.Error[..500] + "\u2026").Trim());
}

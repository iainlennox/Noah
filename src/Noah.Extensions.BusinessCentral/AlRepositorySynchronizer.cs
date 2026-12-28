using System.ComponentModel;
using System.Diagnostics;

namespace Noah.Extensions.BusinessCentral;

public sealed record BusinessCentralGitOptions
{
    public string? BaseBranch { get; init; }
    public string RemoteName { get; init; } = "origin";
    public bool PullBeforeWork { get; init; } = true;
    public bool AllowOffline { get; init; }

    internal string NormalizedRemoteName
        => string.IsNullOrWhiteSpace(RemoteName) ? "origin" : RemoteName.Trim();
}

internal interface IAlRepositorySynchronizer
{
    Task<AlRepositorySyncResult> SynchronizeAsync(string workingDirectory, CancellationToken ct);
    Task<AlRepositorySyncResult> CreateWorkBranchAsync(
        AlRepositorySyncResult synchronizedRepository,
        string branchName,
        CancellationToken ct);
    Task<AlWorkBranchValidation> ValidateWorkBranchAsync(
        string workingDirectory,
        string expectedBranch,
        CancellationToken ct);
}

internal interface IAlGitRunner
{
    Task<AlGitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct);
}

internal sealed record AlGitCommandResult(bool Ok, string Output, string Error);

internal sealed record AlWorkBranchValidation(bool Succeeded, string? CurrentBranch = null, string? Message = null);

internal sealed record AlRepositorySyncResult(
    bool Required,
    bool Succeeded,
    string? Repository = null,
    string? BaseBranch = null,
    string? Branch = null,
    string? Upstream = null,
    string? Revision = null,
    string? Message = null)
{
    public static AlRepositorySyncResult NotRequired { get; } = new(false, true);

    public static AlRepositorySyncResult Fail(string message, string? repository = null, string? baseBranch = null)
        => new(true, false, repository, baseBranch, Message: message);
}

/// <summary>Brings an existing AL extension's primary branch up to date before a workflow begins.</summary>
internal sealed class GitAlRepositorySynchronizer : IAlRepositorySynchronizer
{
    private readonly IAlGitRunner _git;
    private readonly BusinessCentralGitOptions _options;

    public GitAlRepositorySynchronizer()
        : this(new ProcessAlGitRunner(), new BusinessCentralGitOptions())
    {
    }

    internal GitAlRepositorySynchronizer(IAlGitRunner git, BusinessCentralGitOptions? options = null)
    {
        _git = git;
        _options = options ?? new BusinessCentralGitOptions();
    }

    public async Task<AlRepositorySyncResult> SynchronizeAsync(string workingDirectory, CancellationToken ct)
    {
        var hasExtension = File.Exists(Path.Combine(workingDirectory, "app.json"));
        var repository = FindRepository(workingDirectory);
        if (repository is null)
            return hasExtension
                ? AlRepositorySyncResult.Fail(
                    "An existing Business Central extension must be inside a Git repository before changes can begin. " +
                    "Create or clone the repository, configure its remote, then retry.")
                : AlRepositorySyncResult.NotRequired;

        var branchResult = await _git.RunAsync(repository, ["branch", "--show-current"], ct).ConfigureAwait(false);
        if (!branchResult.Ok)
            return AlRepositorySyncResult.Fail($"Could not determine the current Git branch: {branchResult.Error}", repository);

        var branch = branchResult.Output.Trim();
        if (string.IsNullOrWhiteSpace(branch))
            return AlRepositorySyncResult.Fail(
                "The Git repository has a detached HEAD. Check out the configured or remote-default base branch before starting Business Central changes.",
                repository,
                branch);

        var configuredBase = _options.BaseBranch?.Trim();
        string? expectedBase = configuredBase;
        var hasRemotes = true;
        if (string.IsNullOrWhiteSpace(expectedBase))
        {
            var remote = _options.NormalizedRemoteName;
            var remoteDefault = await _git.RunAsync(
                repository, ["symbolic-ref", "--quiet", "--short", $"refs/remotes/{remote}/HEAD"], ct).ConfigureAwait(false);
            if (remoteDefault.Ok && !string.IsNullOrWhiteSpace(remoteDefault.Output))
            {
                var value = remoteDefault.Output.Trim();
                expectedBase = value.StartsWith(remote + "/", StringComparison.Ordinal)
                    ? value[(remote.Length + 1)..]
                    : value;
            }
            else if (_options.AllowOffline)
            {
                expectedBase = branch;
            }
            else
            {
                var remotesResult = await _git.RunAsync(repository, ["remote"], ct).ConfigureAwait(false);
                var remotes = remotesResult.Ok
                    ? remotesResult.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
                if (remotes.Length == 0)
                {
                    hasRemotes = false;
                    expectedBase = branch;
                }
                else
                {
                    return AlRepositorySyncResult.Fail(
                        $"Could not determine the default branch for remote '{remote}'. Configure businessCentral.git.baseBranch or enable allowOffline.",
                        repository,
                        branch);
                }
            }
        }

        if (!branch.Equals(expectedBase, StringComparison.Ordinal))
            return AlRepositorySyncResult.Fail(
                $"The Git repository is on branch '{branch}'. Check out base branch '{expectedBase}' before starting Business Central changes.",
                repository,
                branch);

        var status = await _git.RunAsync(repository, ["status", "--porcelain", "--untracked-files=normal"], ct).ConfigureAwait(false);
        if (!status.Ok)
            return AlRepositorySyncResult.Fail($"Could not inspect the Git working tree: {status.Error}", repository, branch);
        if (!string.IsNullOrWhiteSpace(status.Output))
            return AlRepositorySyncResult.Fail(
                UncommittedWorkGuard.RefusalMessage,
                repository,
                branch);

        var upstreamResult = await _git.RunAsync(
            repository, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}"], ct).ConfigureAwait(false);
        var hasUpstream = upstreamResult.Ok && !string.IsNullOrWhiteSpace(upstreamResult.Output);
        if (!hasUpstream && !_options.AllowOffline)
        {
            if (hasRemotes)
            {
                var remotesResult = await _git.RunAsync(repository, ["remote"], ct).ConfigureAwait(false);
                var remotes = remotesResult.Ok
                    ? remotesResult.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
                hasRemotes = remotes.Length > 0;
            }

            if (hasRemotes)
            {
                return AlRepositorySyncResult.Fail(
                    $"Branch '{branch}' has no usable upstream branch. Configure a remote tracking branch before starting Business Central changes.",
                    repository,
                    branch);
            }
        }

        var upstream = hasUpstream ? upstreamResult.Output.Trim() : null;
        string? synchronizationMessage = null;
        if (_options.PullBeforeWork && hasUpstream)
        {
            var pull = await _git.RunAsync(repository, ["pull", "--ff-only"], ct).ConfigureAwait(false);
            if (!pull.Ok && !_options.AllowOffline)
                return AlRepositorySyncResult.Fail(
                    $"Could not fast-forward '{branch}' from '{upstream}': {pull.Error}", repository, branch);
            synchronizationMessage = pull.Ok
                ? (string.IsNullOrWhiteSpace(pull.Output) ? "Repository is up to date." : pull.Output.Trim())
                : $"Offline mode: continuing without pulling '{upstream}' because {pull.Error}";
        }
        else
        {
            synchronizationMessage = hasUpstream
                ? "Repository synchronization was skipped by configuration."
                : (!hasRemotes
                    ? "Offline mode: local repository has no remotes configured."
                    : "Offline mode: no upstream branch is configured.");
        }

        var revisionResult = await _git.RunAsync(repository, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
        if (!revisionResult.Ok)
            return AlRepositorySyncResult.Fail(
                $"The base revision could not be read after repository synchronization: {revisionResult.Error}", repository, branch);

        return new AlRepositorySyncResult(
            Required: true,
            Succeeded: true,
            Repository: repository,
            BaseBranch: branch,
            Upstream: upstream,
            Revision: revisionResult.Output.Trim(),
            Message: synchronizationMessage);
    }

    public async Task<AlRepositorySyncResult> CreateWorkBranchAsync(
        AlRepositorySyncResult synchronizedRepository,
        string branchName,
        CancellationToken ct)
    {
        if (!synchronizedRepository.Required) return synchronizedRepository;
        if (!synchronizedRepository.Succeeded || string.IsNullOrWhiteSpace(synchronizedRepository.Repository))
            return synchronizedRepository with { Succeeded = false, Message = "Synchronize the repository before creating a work branch." };

        var created = await _git.RunAsync(
            synchronizedRepository.Repository, ["switch", "-c", branchName], ct).ConfigureAwait(false);
        return created.Ok
            ? synchronizedRepository with
            {
                Branch = branchName,
                Message = $"Repository is up to date and work branch '{branchName}' was created.",
            }
            : synchronizedRepository with
            {
                Succeeded = false,
                Message = $"The primary branch was updated, but work branch '{branchName}' could not be created: {created.Error}",
            };
    }

    public async Task<AlWorkBranchValidation> ValidateWorkBranchAsync(
        string workingDirectory,
        string expectedBranch,
        CancellationToken ct)
    {
        var repository = FindRepository(workingDirectory);
        if (repository is null)
            return new(false, Message: "The workflow work branch cannot be verified because no Git repository was found.");
        var current = await _git.RunAsync(repository, ["branch", "--show-current"], ct).ConfigureAwait(false);
        if (!current.Ok)
            return new(false, Message: $"Could not determine the current Git branch: {current.Error}");
        var branch = current.Output.Trim();
        return branch.Equals(expectedBranch, StringComparison.Ordinal)
            ? new(true, branch)
            : new(false, branch,
                $"The active Business Central workflow belongs to branch '{expectedBranch}', but the repository is on '{branch}'. Check out the workflow branch before changing or completing files.");
    }

    private static string? FindRepository(string workingDirectory)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(workingDirectory)); current is not null; current = current.Parent)
        {
            var marker = Path.Combine(current.FullName, ".git");
            if (BusinessCentralRepositoryScope.IsGitMarker(marker)) return current.FullName;
        }

        return null;
    }
}

internal sealed class ProcessAlGitRunner : IAlGitRunner
{
    public async Task<AlGitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) return new AlGitCommandResult(false, string.Empty, "Git did not start.");
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw;
            }
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return process.ExitCode == 0
                ? new AlGitCommandResult(true, output.Trim(), string.Empty)
                : new AlGitCommandResult(false, output.Trim(), FirstNonEmpty(error, output, $"git exited with code {process.ExitCode}."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new AlGitCommandResult(false, string.Empty, ex.Message);
        }
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "Unknown Git error.";
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Agent;

namespace Noah.Cli;

/// <summary>
/// User-space, bounded continuation loop for an already-approved Business Central workflow.
/// Each pass starts a fresh agent session and advances at most one implementation task.
/// </summary>
public static class RalphMode
{
    internal const int CompleteExitCode = 0;
    internal const int FailureExitCode = 1;
    internal const int InvalidWorkflowExitCode = 2;
    internal const int ReviewRequiredExitCode = 3;
    internal const int NoProgressExitCode = 4;
    internal const int IterationLimitExitCode = 5;

    public static async Task<int> RunAsync(
        Agent agent,
        SessionFileStore? store,
        BusinessCentralAuthoringOptions authoring,
        string? operatorGuidance,
        int maxIterations,
        int maxNoProgress,
        TextWriter output,
        CancellationToken ct)
    {
        var workflowPath = Path.Combine(agent.WorkingDirectory, AlWorkflowTool.StatePath);
        if (!File.Exists(workflowPath))
        {
            await output.WriteLineAsync(
                "Ralph requires an existing Business Central workflow. Create and approve the specification and implementation plan in TUI mode first.").ConfigureAwait(false);
            return InvalidWorkflowExitCode;
        }

        var sharedSkill = await agent.Skills.GetInstructionsAsync("business-central-al", ct).ConfigureAwait(false);
        var changeSkill = await agent.Skills.GetInstructionsAsync("business-central-change", ct).ConfigureAwait(false);
        if (sharedSkill is null || changeSkill is null)
        {
            await output.WriteLineAsync("The bundled Business Central change skills are unavailable.").ConfigureAwait(false);
            return InvalidWorkflowExitCode;
        }

        var repositoryBoundary = BusinessCentralRepositoryScope.FindBoundary(agent.WorkingDirectory);
        agent.Guards.ConfineFileAccessTo(repositoryBoundary);
        var reviewPolicy = new BusinessCentralReviewPolicy(agent.WorkingDirectory);
        agent.Hooks.OnToolCall(reviewPolicy.EvaluateAsync);
        agent.Context.SystemOverride = string.Join("\n\n", new[]
        {
            agent.Context.SystemOverride,
            BusinessCentralPrompt.Default,
            authoring.PromptSection(),
            $"### Business Central repository boundary\nLocal source access is confined to: {repositoryBoundary}",
            $"### Loaded skill: business-central-al\n{sharedSkill}",
            $"### Loaded skill: business-central-change\n{changeSkill}",
            """
            ### Ralph continuation mode
            Work on exactly one existing implementation-plan task per turn. Do not initialize,
            replace, broaden or approve the specification or plan. Human review remains mandatory:
            submit source changes through vscode_review and wait for the developer's decision.
            Mark a task complete only after its required validation succeeds. Never publish, install,
            synchronize schemas or upgrade data. The host, not the model, decides whether another
            iteration runs.
            """,
        }.Where(value => !string.IsNullOrWhiteSpace(value)));

        using var subscription = agent.Subscribe(@event =>
        {
            if (@event.Kind == AgentEventKind.ModelRequest) TryPersist(agent, store);
            WriteEvent(output, @event);
        });
        var unchangedIterations = 0;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            RalphWorkflowSnapshot workflow;
            try
            {
                workflow = RalphWorkflowSnapshot.Read(workflowPath);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                await output.WriteLineAsync($"Could not read the Business Central workflow: {ex.Message}").ConfigureAwait(false);
                return InvalidWorkflowExitCode;
            }

            if (workflow.IsComplete)
            {
                await output.WriteLineAsync("Ralph completed: every implementation task is complete.").ConfigureAwait(false);
                return CompleteExitCode;
            }

            if (!workflow.Confirmed || !workflow.PlanConfirmed)
            {
                await output.WriteLineAsync(
                    "Ralph stopped: the specification and implementation plan require human review and confirmation in TUI mode.").ConfigureAwait(false);
                return ReviewRequiredExitCode;
            }

            var task = workflow.CurrentTask;
            if (task is null)
            {
                await output.WriteLineAsync("Ralph stopped: the confirmed workflow has no incomplete task to run.").ConfigureAwait(false);
                return InvalidWorkflowExitCode;
            }

            var before = WorkspaceFingerprint(repositoryBoundary);
            await agent.StartNewSessionAsync(ct).ConfigureAwait(false);
            await output.WriteLineAsync($"Ralph iteration {iteration}/{maxIterations}: task {task.Number} — {task.Title}").ConfigureAwait(false);

            var response = await agent.SendAsync(BuildPrompt(task, iteration, maxIterations, operatorGuidance), ct)
                .ConfigureAwait(false);
            TryPersist(agent, store);
            if (!response.Ok)
            {
                await output.WriteLineAsync($"Ralph stopped after an agent failure: {response.Error ?? response.Text}").ConfigureAwait(false);
                return FailureExitCode;
            }

            var after = WorkspaceFingerprint(repositoryBoundary);
            unchangedIterations = string.Equals(before, after, StringComparison.Ordinal)
                ? unchangedIterations + 1
                : 0;

            if (unchangedIterations >= maxNoProgress)
            {
                await output.WriteLineAsync(
                    $"Ralph stopped after {unchangedIterations} consecutive iteration(s) without workspace or workflow changes.").ConfigureAwait(false);
                return NoProgressExitCode;
            }
        }

        var final = RalphWorkflowSnapshot.Read(workflowPath);
        if (final.IsComplete)
        {
            await output.WriteLineAsync("Ralph completed: every implementation task is complete.").ConfigureAwait(false);
            return CompleteExitCode;
        }

        await output.WriteLineAsync($"Ralph stopped at the configured limit of {maxIterations} iteration(s).").ConfigureAwait(false);
        return IterationLimitExitCode;
    }

    private static string BuildPrompt(
        RalphWorkflowTask task,
        int iteration,
        int maxIterations,
        string? operatorGuidance)
    {
        var guidance = string.IsNullOrWhiteSpace(operatorGuidance)
            ? string.Empty
            : $"\n\nOperator guidance for this run:\n{operatorGuidance.Trim()}";
        return $"""
            Continue the existing, human-approved Business Central implementation workflow.
            This is Ralph iteration {iteration} of at most {maxIterations}.

            Work only on task {task.Number}: {task.Title}

            Read the workflow state, approved specification, implementation plan and relevant project
            source before acting. Start this task through al_workflow if it is still pending. Prepare each
            source change through vscode_review so the developer can approve or reject it. Run the
            proportionate compiler/tests and complete the task through al_workflow only when its work is
            genuinely finished. Do not begin another task in this turn. End with a concise status that
            identifies completed validation or the concrete blocker.{guidance}
            """;
    }

    private static void WriteEvent(TextWriter output, AgentEvent @event)
    {
        try
        {
            switch (@event.Kind)
            {
                case AgentEventKind.ToolCall when @event.ToolCall is not null:
                    output.WriteLine($"  → {@event.ToolCall.Name}");
                    break;
                case AgentEventKind.ToolResult when @event.ToolResult is not null:
                    output.WriteLine($"  {(@event.ToolResult.IsError ? "✗" : "✓")} {@event.ToolResult.ToolName}");
                    break;
                case AgentEventKind.Error when !string.IsNullOrWhiteSpace(@event.Text):
                    output.WriteLine($"  error: {@event.Text}");
                    break;
            }
            output.Flush();
        }
        catch
        {
            // Progress rendering must not interrupt the loop.
        }
    }

    private static void TryPersist(Agent agent, SessionFileStore? store)
    {
        try { store?.Save(agent.Tree); }
        catch { /* Session persistence must not interrupt task execution. */ }
    }

    internal static string WorkspaceFingerprint(string root)
    {
        var entries = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => IncludeInFingerprint(root, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
            {
                var info = new FileInfo(path);
                return $"{Path.GetRelativePath(root, path)}\0{info.Length}\0{info.LastWriteTimeUtc.Ticks}\n";
            });
        var bytes = Encoding.UTF8.GetBytes(string.Concat(entries));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static bool IncludeInFingerprint(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(segment => segment is ".git" or "bin" or "obj" or ".alpackages")) return false;
        if (relative.Equals(Path.Combine(".noah", "session.json"), StringComparison.OrdinalIgnoreCase)) return false;
        if (relative.Equals(Path.Combine(".noah", "config.json"), StringComparison.OrdinalIgnoreCase)) return false;
        if (relative.Equals(Path.Combine(".irl", "session.json"), StringComparison.OrdinalIgnoreCase)) return false;
        if (relative.Equals(Path.Combine(".irl", "config.json"), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}

internal sealed record RalphWorkflowSnapshot(
    bool Confirmed,
    bool PlanConfirmed,
    string Phase,
    IReadOnlyList<RalphWorkflowTask> Tasks)
{
    public bool IsComplete =>
        Phase.Equals("complete", StringComparison.OrdinalIgnoreCase)
        || (Tasks.Count > 0 && Tasks.All(task => task.Status.Equals("complete", StringComparison.OrdinalIgnoreCase)));

    public RalphWorkflowTask? CurrentTask =>
        Tasks.FirstOrDefault(task => task.Status.Equals("in_progress", StringComparison.OrdinalIgnoreCase))
        ?? Tasks.FirstOrDefault(task => task.Status.Equals("pending", StringComparison.OrdinalIgnoreCase));

    public static RalphWorkflowSnapshot Read(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var confirmed = root.TryGetProperty("confirmed", out var confirmedValue) && confirmedValue.GetBoolean();
        var planConfirmed = root.TryGetProperty("planConfirmed", out var planValue) && planValue.GetBoolean();
        var phase = root.TryGetProperty("phase", out var phaseValue)
            ? phaseValue.GetString() ?? string.Empty
            : string.Empty;
        var tasks = root.TryGetProperty("tasks", out var taskValues) && taskValues.ValueKind == JsonValueKind.Array
            ? taskValues.EnumerateArray().Select(task => new RalphWorkflowTask(
                task.GetProperty("number").GetInt32(),
                task.GetProperty("title").GetString() ?? string.Empty,
                task.GetProperty("status").GetString() ?? string.Empty)).ToList()
            : new List<RalphWorkflowTask>();
        return new RalphWorkflowSnapshot(confirmed, planConfirmed, phase, tasks);
    }
}

internal sealed record RalphWorkflowTask(int Number, string Title, string Status);

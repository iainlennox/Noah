using System.Text.Json;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Agent;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;

namespace Noah.Cli;

/// <summary>
/// Gives each task of an approved Business Central plan a fresh conversation. The
/// specification, the plan and the review rules stay the same; only the context is cleared.
/// </summary>
public sealed partial class TuiApp
{
    private const string BusinessCentralSkill = "business-central-al";

    private bool _workflowHooksRegistered;
    private int? _workflowTaskReady;   // The next task, once the one before it is finished.
    private bool _workflowTurnFinished; // The model has nothing more to do in this turn.
    private bool _workflowPlanConfirmed;
    private int _workflowCompleted;

    private bool UsesFreshWorkflowContext => _businessCentralPosture
        && (_agent.Services.GetService(typeof(BusinessCentralTaskOptions)) as BusinessCentralTaskOptions
            ?? new BusinessCentralTaskOptions()).FreshContext;

    private RalphWorkflowSnapshot? ReadWorkflow()
    {
        try
        {
            var path = AlWorkflowTool.ResolveStatePath(_agent.WorkingDirectory);
            return File.Exists(path) ? RalphWorkflowSnapshot.Read(path) : null;
        }
        catch (Exception ex) when (IsFileProblem(ex) || ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The next task of an approved plan, or null when one is in progress or none is left.</summary>
    private static RalphWorkflowTask? NextWorkflowTask(RalphWorkflowSnapshot? workflow)
        => workflow is { PlanConfirmed: true, Phase: "implementing" }
           && workflow.CurrentTask is { Status: "pending" } task ? task : null;

    private void BeginWorkflowTurn()
    {
        _workflowTurnFinished = false;
        if (!UsesFreshWorkflowContext) return;
        if (!_workflowHooksRegistered)
        {
            _agent.Hooks.OnToolCall(StopAfterWorkflowTaskAsync);
            _agent.Hooks.OnToolResult(WatchWorkflowAsync);
            _workflowHooksRegistered = true;
        }
        RememberWorkflow(ReadWorkflow());
    }

    private void RememberWorkflow(RalphWorkflowSnapshot? workflow)
    {
        _workflowPlanConfirmed = workflow?.PlanConfirmed ?? false;
        _workflowCompleted = workflow?.Tasks.Count(task => task.Status == "complete") ?? 0;
    }

    private Task<ToolResultArgs> WatchWorkflowAsync(ToolResultArgs args, CancellationToken ct)
    {
        if (!args.IsError && args.ToolName == "al_workflow" && UsesFreshWorkflowContext)
        {
            var workflow = ReadWorkflow();
            var advanced = workflow is not null
                && ((workflow.PlanConfirmed && !_workflowPlanConfirmed)
                    || workflow.Tasks.Count(task => task.Status == "complete") > _workflowCompleted);
            if (advanced && NextWorkflowTask(workflow) is { } next)
            {
                _workflowTaskReady = next.Number;
                _workflowTurnFinished = true;
            }
            RememberWorkflow(workflow);
        }
        return Task.FromResult(args);
    }

    private Task<ToolCallArgs> StopAfterWorkflowTaskAsync(ToolCallArgs args, CancellationToken ct)
    {
        if (!_workflowTurnFinished || !UsesFreshWorkflowContext) return Task.FromResult(args);
        var payload = NoahJson.Serialize(new
        {
            tool = args.ToolName,
            reason = $"Stop here with a short summary. Noah starts task {_workflowTaskReady} in a new conversation.",
        });
        return Task.FromResult(new ToolCallArgs("guard_blocked", NoahJson.Parse(payload), args.Services));
    }

    /// <summary>Returns the opening prompt of the next task when the turn finished the one before it.</summary>
    private async Task<string?> AfterWorkflowTurnAsync(AgentResponse response, CancellationToken ct)
    {
        _workflowTurnFinished = false;
        if (_workflowTaskReady is null || !UsesFreshWorkflowContext) return null;
        if (NextWorkflowTask(ReadWorkflow()) is not { } next)
        {
            _workflowTaskReady = null; // It was started in this conversation, or the plan changed.
            return null;
        }
        if (!response.Ok || ct.IsCancellationRequested)
        {
            TaskLine(TerminalTheme.Amber, $"Task {next.Number} is next. Type continue to start it with a fresh context.");
            return null;
        }
        // A message typed meanwhile belongs to this conversation, so answer it first.
        return HasQueuedInput ? null : await StartNextWorkflowTaskAsync(ct).ConfigureAwait(false);
    }

    private bool ShouldResumeWorkflow()
        => _taskRun is null && UsesFreshWorkflowContext && NextWorkflowTask(ReadWorkflow()) is not null;

    private async Task ResumeWorkflowAsync(CancellationToken ct)
    {
        if (await StartNextWorkflowTaskAsync(ct).ConfigureAwait(false) is { } prompt)
            await RunTurnAsync(prompt, ct).ConfigureAwait(false);
    }

    private async Task<string?> StartNextWorkflowTaskAsync(CancellationToken ct)
    {
        if (NextWorkflowTask(ReadWorkflow()) is not { } task) return null;

        // A new session drops the review rules, so nothing may be sent until they are back.
        var instructions = await _agent.Skills.GetInstructionsAsync(BusinessCentralSkill, ct).ConfigureAwait(false);
        if (instructions is null)
        {
            TaskLine(TerminalTheme.Error, $"The {BusinessCentralSkill} skill was not found, so task {task.Number} was not started.");
            return null;
        }
        var skills = WorkflowSkillsInUse();
        if (!await StartNewSessionAsync(ct).ConfigureAwait(false)) return null;

        EnterBusinessCentralPosture(instructions);
        RestoreWorkflowTasks();
        _input.RefreshBanner();
        TaskLine(TerminalTheme.Teal, $"Task {task.Number}: {task.Title}");
        return BuildWorkflowPrompt(task, skills);
    }

    /// <summary>The workflow skills this conversation loaded; the next one needs them too.</summary>
    private IReadOnlyList<string> WorkflowSkillsInUse()
    {
        var skills = _agent.Tree.Linearize()
            .SelectMany(message => message.ToolCalls ?? [])
            .Where(call => call.Name == "skill_load")
            .Select(call => call.Arguments.ValueKind == JsonValueKind.Object
                && call.Arguments.TryGetProperty("name", out var name) ? name.GetString() : null)
            .OfType<string>()
            .Where(name => name.StartsWith("business-central-", StringComparison.OrdinalIgnoreCase)
                && !name.Equals(BusinessCentralSkill, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return skills.Length > 0 ? skills : ["business-central-change"];
    }

    internal static string BuildWorkflowPrompt(RalphWorkflowTask task, IReadOnlyList<string> skills)
        => $"""
            Continue the approved Business Central workflow with task {task.Number}, and only that task:

            {task.Title}

            This is a new conversation. The specification and plan are already approved: do not initialize,
            redraft or re-plan them unless the task proves them wrong.

            1. Load {string.Join(" and ", skills)} with skill_load, then call al_workflow with action status. It lists
               the finished tasks with their summaries, and the documentation pages already fetched.
            2. Read Docs/extension-spec.md and the source files this task touches. Part of the task may
               already be done, so check first.
            3. Call al_workflow with action start and taskNumber {task.Number} before changing files. Present every
               file through vscode_review, as before, and wait for the developer's decision.
            4. Validate the work, then call al_workflow with action complete and a short summary of what you
               built and what later tasks need to know. Stop after that; Noah starts the next task.

            If you cannot finish, stop and explain what is in the way.
            """;
}

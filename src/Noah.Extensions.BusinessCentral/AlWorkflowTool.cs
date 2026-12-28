using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noah.Sdk.Context;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Persists branch-protected material-change and small-edit workflows for an AL extension.</summary>
public sealed partial class AlWorkflowTool : ITool
{
    public const string StatePath = ".noah/business-central-workflow.json";
    public const string LegacyStatePath = ".irl/business-central-workflow.json";
    internal const string SpecPath = "Docs/extension-spec.md";
    internal const string PlanPath = "Docs/implementation-plan.md";
    internal const string VerificationPath = "Docs/verification-report.md";
    internal const string HistoryPath = "Docs/workflows";
    internal const long DefaultContextWindowTokens = 256_000;
    private readonly BusinessCentralAuthoringOptions _authoring;
    private readonly IAlRepositorySynchronizer _repositorySynchronizer;
    private readonly VerificationEvidenceStore _evidence;
    private readonly AlTaskCommitter? _committer;

    public AlWorkflowTool()
        : this(new BusinessCentralAuthoringOptions(), new GitAlRepositorySynchronizer(), new VerificationEvidenceStore())
    {
    }

    public AlWorkflowTool(BusinessCentralAuthoringOptions authoring)
        : this(authoring, new GitAlRepositorySynchronizer(), new VerificationEvidenceStore())
    {
    }

    internal AlWorkflowTool(
        BusinessCentralAuthoringOptions authoring,
        IAlRepositorySynchronizer repositorySynchronizer,
        VerificationEvidenceStore? evidence = null,
        AlTaskCommitter? committer = null)
    {
        _authoring = authoring;
        _repositorySynchronizer = repositorySynchronizer;
        _evidence = evidence ?? new VerificationEvidenceStore();
        _committer = committer;
    }

    public ToolSchema Schema { get; } = new(
        "al_workflow",
        "Creates and updates branch-protected material-change or lightweight small-edit workflows for a Business Central extension.",
        AlToolSupport.Schema("Manage Business Central material-change and small-edit workflows.",
            """
            {"action":{"type":"string","enum":["initialize","initialize_small","draft","confirm","plan","confirm_plan","start","complete","complete_small","abandon","status"]},
             "title":{"type":"string","description":"Short extension title."},
             "prompt":{"type":"string","description":"The user's original request, required by initialize and initialize_small."},
             "questions":{"type":"array","maxItems":5,"items":{"type":"string"},"description":"Up to five clarification questions."},
             "clarifications":{"type":"string","description":"Markdown summary of the user's answers."},
             "specification":{"type":"string","description":"Complete Markdown specification body."},
             "tasks":{"type":"array","maxItems":10,"items":{"type":"string"},"description":"Dependency-ordered implementation tasks. Every task must leave the project compilable; create referenced objects before consumers and permission sets after all objects they grant access to."},
             "contextWindowTokens":{"type":"integer","minimum":128000,"description":"Compaction threshold for this workflow. Defaults to 256000 on initialize and may be increased during planning when the selected model supports it."},
             "validationReceiptIds":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"string"},"description":"Successful current-source receipt IDs returned by al_validate or al_test; required by complete_small."},
             "abandonmentReason":{"type":"string","description":"Developer-approved reason for abandoning an incomplete workflow; required by abandon."},
             "taskNumber":{"type":"integer","minimum":1,"maximum":10,"description":"One-based task number for start or complete."},
             "summary":{"type":"string","description":"For complete and complete_small: a few sentences on what was built and anything later tasks need to know. Later tasks start in a new conversation and see only this, the specification and the plan."}}
            """, "action"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var action = AlToolSupport.String(arguments, "action")?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(action)) return ToolResult.Fail("The 'action' argument is required.");

            string? initialPrompt = null;
            string? initialTitle = null;
            IReadOnlyList<string> initialQuestions = Array.Empty<string>();
            string? initialWorkflowId = null;
            string? workBranchName = null;
            AlRepositorySyncResult? repositorySync = null;
            var isInitialization = action is "initialize" or "initialize_small";
            var isSmallInitialization = action == "initialize_small";
            if (isInitialization)
            {
                initialPrompt = AlToolSupport.String(arguments, "prompt");
                if (string.IsNullOrWhiteSpace(initialPrompt))
                    return ToolResult.Fail($"The 'prompt' argument is required by {action}.");
                initialQuestions = isSmallInitialization ? Array.Empty<string>() : Strings(arguments, "questions");
                if (initialQuestions.Count > 5) return ToolResult.Fail("At most five clarification questions are allowed.");
                initialTitle = AlToolSupport.String(arguments, "title")
                    ?? (isSmallInitialization ? "Small Business Central Edit" : "Business Central Extension");
                initialWorkflowId = NewWorkflowId();
                workBranchName = WorkBranchName(
                    AlToolSupport.String(arguments, "title") ?? initialPrompt,
                    initialWorkflowId);
                repositorySync = await _repositorySynchronizer
                    .SynchronizeAsync(context.WorkingDirectory, ct)
                    .ConfigureAwait(false);
                if (!repositorySync.Succeeded)
                    return ToolResult.Fail(repositorySync.Message ?? "The existing extension repository could not be synchronized.");
            }

            var stateFile = ResolveStatePath(context.WorkingDirectory);
            var state = await ReadStateAsync(stateFile, ct).ConfigureAwait(false);
            string? archivedPath = null;
            string? commitSubject = null;
            string? summary = null;
            if (state?.ContextWindowTokens is { } savedWindow)
                ApplyContextWindow(context, savedWindow);
            if (isInitialization && state is not null && !CanArchive(state))
                return ToolResult.Fail(
                    $"Workflow '{state.Title}' ({state.WorkflowId}) is still {state.Phase}. " +
                    "Complete it, or explicitly abandon it with al_workflow action 'abandon' and an abandonmentReason before initializing another workflow.");
            if (isInitialization)
            {
                repositorySync = await _repositorySynchronizer
                    .CreateWorkBranchAsync(repositorySync!, workBranchName!, ct)
                    .ConfigureAwait(false);
                if (!repositorySync.Succeeded)
                    return ToolResult.Fail(repositorySync.Message ?? "The work branch could not be created.");
            }
            if (action is "start" or "complete" or "complete_small"
                && !string.IsNullOrWhiteSpace(state?.Branch))
            {
                var branchValidation = await _repositorySynchronizer
                    .ValidateWorkBranchAsync(context.WorkingDirectory, state.Branch, ct)
                    .ConfigureAwait(false);
                if (!branchValidation.Succeeded)
                    return ToolResult.Fail(branchValidation.Message ?? "The active Git branch does not match the Business Central workflow branch.");
            }
            switch (action)
            {
                case "initialize":
                case "initialize_small":
                    if (state is not null)
                    {
                        archivedPath = await ArchiveWorkflowAsync(state, context.WorkingDirectory, ct).ConfigureAwait(false);
                    }
                    var initialWindow = ContextWindow(arguments) ?? DefaultContextWindowTokens;
                    state = new WorkflowState
                    {
                        WorkflowId = initialWorkflowId!,
                        Title = initialTitle!,
                        Prompt = initialPrompt!,
                        Questions = initialQuestions,
                        Repository = repositorySync?.Repository,
                        BaseBranch = repositorySync?.BaseBranch,
                        BaseRevision = repositorySync?.Revision,
                        Branch = repositorySync?.Branch,
                        IsSmallEdit = isSmallInitialization,
                        DocumentationBaselineCaptured = !isSmallInitialization,
                        ReadmeBaselineHash = isSmallInitialization ? null : DocumentationHash(context.WorkingDirectory, "README.md"),
                        ChangelogBaselineHash = isSmallInitialization ? null : DocumentationHash(context.WorkingDirectory, "CHANGELOG.md"),
                        Phase = isSmallInitialization ? "implementing-small" : "clarifying",
                        ContextWindowTokens = ApplyContextWindow(context, initialWindow),
                        Authoring = _authoring.IsComplete ? _authoring : null,
                        CreatedOn = CurrentDate(),
                    };
                    break;

                case "abandon":
                    if (state is null) return MissingWorkflow();
                    if (CanArchive(state))
                        return ToolResult.Fail($"Workflow '{state.Title}' is already {state.Phase} and does not need to be abandoned.");
                    var abandonmentReason = AlToolSupport.String(arguments, "abandonmentReason");
                    if (string.IsNullOrWhiteSpace(abandonmentReason))
                        return ToolResult.Fail(
                            "The 'abandonmentReason' argument is required. Only abandon a workflow after the developer explicitly approves doing so.");
                    state = state with
                    {
                        Phase = "abandoned",
                        AbandonmentReason = abandonmentReason,
                        AbandonedOn = CurrentTimestamp(),
                    };
                    break;

                case "draft":
                    if (state is null) return MissingWorkflow();
                    if (state.SpecificationReview == "changes_requested" && string.IsNullOrWhiteSpace(state.SpecificationFeedback))
                        return ToolResult.Fail("Collect the user's requested specification changes through al_questions before revising the draft.");
                    var specification = AlToolSupport.String(arguments, "specification");
                    if (string.IsNullOrWhiteSpace(specification)) return ToolResult.Fail("The 'specification' argument is required by draft.");
                    state = state with
                    {
                        Clarifications = AlToolSupport.String(arguments, "clarifications"),
                        Specification = specification,
                        Confirmed = false,
                        SpecificationReview = "pending",
                        SpecificationFeedback = null,
                        PlanConfirmed = false,
                        PlanReview = "pending",
                        Phase = "awaiting-confirmation",
                        Tasks = Array.Empty<WorkflowTask>(),
                    };
                    break;

                case "confirm":
                    if (state is null) return MissingWorkflow();
                    if (string.IsNullOrWhiteSpace(state.Specification)) return ToolResult.Fail("Draft the specification before confirming it.");
                    if (state.SpecificationReview != "approved")
                        return ToolResult.Fail("The user must review and approve Docs/extension-spec.md through al_questions before confirming it.");
                    state = state with { Confirmed = true, Phase = "confirmed" };
                    break;

                case "plan":
                    if (state is null) return MissingWorkflow();
                    if (!state.Confirmed) return ToolResult.Fail("The user must confirm the specification before planning implementation.");
                    if (state.PlanReview == "changes_requested" && string.IsNullOrWhiteSpace(state.PlanFeedback))
                        return ToolResult.Fail("Collect the user's requested plan changes through al_questions before revising the plan.");
                    var taskTitles = Strings(arguments, "tasks");
                    if (taskTitles.Count is < 1 or > 10) return ToolResult.Fail("The plan must contain between one and ten tasks.");
                    taskTitles = EnsureDocumentationTask(taskTitles);
                    if (taskTitles.Count > 10)
                        return ToolResult.Fail(
                            "The implementation plan must keep README.md and CHANGELOG.md current and may contain at most ten tasks. " +
                            "Consolidate implementation tasks so the final documentation task fits within the plan.");
                    var taskOrderError = ValidateTaskOrder(taskTitles);
                    if (taskOrderError is not null) return ToolResult.Fail(taskOrderError);
                    var plannedWindow = ContextWindow(arguments);
                    state = state with
                    {
                        Tasks = taskTitles.Select((title, index) => new WorkflowTask(index + 1, title, "pending")).ToList(),
                        PlanConfirmed = false,
                        PlanReview = "pending",
                        PlanFeedback = null,
                        Phase = "awaiting-plan-confirmation",
                        ContextWindowTokens = plannedWindow is { } requestedWindow
                            ? ApplyContextWindow(context, requestedWindow)
                            : state.ContextWindowTokens,
                    };
                    break;

                case "confirm_plan":
                    if (state is null) return MissingWorkflow();
                    if (state.Tasks.Count == 0) return ToolResult.Fail("Create the implementation plan before confirming it.");
                    if (state.PlanReview != "approved")
                        return ToolResult.Fail("The user must review and approve Docs/implementation-plan.md through al_questions before confirming it.");
                    state = state with { PlanConfirmed = true, Phase = "implementing" };
                    break;

                case "start":
                    if (state is null) return MissingWorkflow();
                    if (!state.PlanConfirmed)
                        return ToolResult.Fail("The user must review and confirm the implementation plan before starting task work.");
                    state = UpdateTask(state, arguments, "in_progress", requirePriorComplete: true, out var startError);
                    if (startError is not null) return ToolResult.Fail(startError);
                    break;

                case "complete":
                    if (state is null) return MissingWorkflow();
                    state = UpdateTask(state, arguments, "complete", requirePriorComplete: false, out var completeError);
                    if (completeError is not null) return ToolResult.Fail(completeError);
                    var completedNumber = AlToolSupport.Int(arguments, "taskNumber", 0);
                    var completedTask = state.Tasks.First(task => task.Number == completedNumber);
                    summary = Summary(arguments);
                    commitSubject = $"Task {completedNumber}: {completedTask.Title}";
                    state = state with
                    {
                        Tasks = state.Tasks.Select(task => task == completedTask ? task with { Summary = summary } : task).ToList(),
                    };
                    if (state.Tasks.All(x => x.Status == "complete"))
                    {
                        var documentationError = ValidateDocumentationUpdated(state, context.WorkingDirectory);
                        if (documentationError is not null) return ToolResult.Fail(documentationError);
                        state = state with { Phase = "complete" };
                    }
                    break;

                case "complete_small":
                    if (state is null) return MissingWorkflow();
                    if (!state.IsSmallEdit || state.Phase != "implementing-small")
                        return ToolResult.Fail("complete_small requires an active small-edit workflow initialized with initialize_small.");
                    var validationReceiptIds = Strings(arguments, "validationReceiptIds")
                        .Distinct(StringComparer.Ordinal).ToList();
                    if (validationReceiptIds.Count is < 1 or > 20)
                        return ToolResult.Fail("Provide between one and twenty validationReceiptIds returned by al_validate or al_test.");
                    var currentSourceHash = VerificationEvidenceStore.HashProjectInputs(context.WorkingDirectory);
                    foreach (var id in validationReceiptIds)
                    {
                        var receipt = _evidence.GetValidationReceipt(context.WorkingDirectory, id);
                        if (receipt is null)
                            return ToolResult.Fail($"Validation receipt '{id}' was not created by al_validate or al_test in this workspace session.");
                        if (!receipt.Succeeded)
                            return ToolResult.Fail($"Validation receipt '{id}' did not pass.");
                        if (!receipt.SourceBindingVerified)
                            return ToolResult.Fail($"Validation receipt '{id}' is not proven to represent the current source deployment.");
                        if (!string.Equals(receipt.SourceHash, currentSourceHash, StringComparison.Ordinal))
                            return ToolResult.Fail($"Validation receipt '{id}' is stale because project inputs changed after validation.");
                    }
                    state = state with { Phase = "complete", ValidationReceiptIds = validationReceiptIds };
                    summary = Summary(arguments);
                    commitSubject = state.Title;
                    break;

                case "status":
                    if (state is null) return MissingWorkflow();
                    return Result(state, context.WorkingDirectory, documentation: _evidence.DocumentationSnapshot().Values);

                default:
                    return ToolResult.Fail($"Unknown workflow action '{action}'.");
            }

            state = state! with
            {
                Authoring = _authoring.IsComplete ? _authoring : state.Authoring,
                CreatedOn = string.IsNullOrWhiteSpace(state.CreatedOn) ? CurrentDate() : state.CreatedOn,
                UpdatedOn = CurrentDate(),
            };
            await WriteStateAndDocumentsAsync(state, context.WorkingDirectory, stateFile, ct).ConfigureAwait(false);
            if (archivedPath is not null)
            {
                var currentVerification = Path.Combine(context.WorkingDirectory, VerificationPath);
                if (File.Exists(currentVerification)) File.Delete(currentVerification);
            }
            // Only a branch this workflow created: elsewhere the changes may not all be its own.
            var commit = commitSubject is not null && _committer is not null && !string.IsNullOrWhiteSpace(state.Branch)
                ? await _committer.CommitAsync(context.WorkingDirectory, commitSubject, summary).ConfigureAwait(false)
                : null;
            return Result(state!, context.WorkingDirectory, archivedPath, repositorySync, commit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return ToolResult.Fail($"Could not update the Business Central workflow: {ex.Message}");
        }
    }

    private static string? Summary(JsonElement arguments)
    {
        const int limit = 800;
        var summary = AlToolSupport.String(arguments, "summary")?.Trim();
        return string.IsNullOrEmpty(summary) ? null : summary.Length <= limit ? summary : summary[..limit] + "\u2026";
    }

    /// <summary>Whether an approved plan still has tasks to do, so its evidence must outlive the conversation.</summary>
    internal static bool IsImplementing(string workingDirectory)
    {
        try
        {
            var path = ResolveStatePath(workingDirectory);
            var state = File.Exists(path) ? NoahJson.Deserialize<WorkflowState>(File.ReadAllText(path)) : null;
            return state is { PlanConfirmed: true, Phase: "implementing" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static WorkflowState UpdateTask(
        WorkflowState state,
        JsonElement arguments,
        string status,
        bool requirePriorComplete,
        out string? error)
    {
        error = null;
        var number = AlToolSupport.Int(arguments, "taskNumber", 0);
        var task = state.Tasks.FirstOrDefault(x => x.Number == number);
        if (task is null)
        {
            error = $"Task {number} does not exist.";
            return state;
        }
        if (requirePriorComplete && state.Tasks.Any(x => x.Number < number && x.Status != "complete"))
        {
            error = "Complete earlier tasks before starting this one.";
            return state;
        }
        if (status == "complete" && task.Status != "in_progress")
        {
            error = $"Start task {number} before completing it.";
            return state;
        }

        return state with
        {
            Tasks = state.Tasks.Select(x => x.Number == number ? WithStatus(x, status) : x).ToList(),
        };
    }

    private static WorkflowTask WithStatus(WorkflowTask task, string status)
    {
        if (task.Status == status) return task;
        var now = DateTimeOffset.UtcNow;
        return status == "complete"
            ? task with { Status = status, Seconds = task.StartedAt is { } started ? Math.Max(0, Math.Round((now - started).TotalSeconds)) : null }
            : task with { Status = status, StartedAt = now, Seconds = null };
    }

    private static string? ValidateTaskOrder(IReadOnlyList<string> tasks)
    {
        for (var index = 0; index < tasks.Count; index++)
        {
            if (!IsPermissionSetTask(tasks[index])) continue;
            for (var later = index + 1; later < tasks.Count; later++)
            {
                if (!IntroducesAlObject(tasks[later])) continue;
                return $"Task {index + 1} creates a permission set before task {later + 1} creates an AL object. " +
                       "Reorder the plan so tables, codeunits, pages, reports, queries, XMLports, enums and interfaces " +
                       "exist before permission sets that can reference them.";
            }
        }

        return null;
    }

    private static IReadOnlyList<string> EnsureDocumentationTask(IReadOnlyList<string> tasks)
    {
        var readmeCovered = tasks.Any(task => task.Contains("readme", StringComparison.OrdinalIgnoreCase));
        var changelogCovered = tasks.Any(task => task.Contains("changelog", StringComparison.OrdinalIgnoreCase));
        if (readmeCovered && changelogCovered) return tasks;

        var missing = !readmeCovered && !changelogCovered
            ? "README and CHANGELOG"
            : !readmeCovered ? "README" : "CHANGELOG";
        return tasks.Concat([$"Update {missing} with the implemented behaviour and user-facing changes"]).ToArray();
    }

    private static string? ValidateDocumentationUpdated(WorkflowState state, string root)
    {
        if (!state.DocumentationBaselineCaptured) return null;

        var unchanged = new List<string>();
        var readme = DocumentationHash(root, "README.md");
        var changelog = DocumentationHash(root, "CHANGELOG.md");
        if (readme is null) return "README.md is missing. Create and update it before completing the workflow.";
        if (changelog is null) return "CHANGELOG.md is missing. Create and update it before completing the workflow.";
        if (readme == state.ReadmeBaselineHash) unchanged.Add("README.md");
        if (changelog == state.ChangelogBaselineHash) unchanged.Add("CHANGELOG.md");
        return unchanged.Count == 0
            ? null
            : $"Keep project documentation current before completing the workflow. Update {string.Join(" and ", unchanged)} to describe this work.";
    }

    internal static string? DocumentationHash(string root, string name)
    {
        var path = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(file => Path.GetFileName(file).Equals(name, StringComparison.OrdinalIgnoreCase));
        return path is null
            ? null
            : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    private static bool IsPermissionSetTask(string task)
        => task.Contains("permission set", StringComparison.OrdinalIgnoreCase)
           || task.Contains("permissionset", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b\S+\.(?:md|markdown|txt|json)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentationFileRegex();

    [GeneratedRegex(@"\b(?:verification|test|audit|status|coverage|bug|summary)\s+reports?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocReportPhraseRegex();

    [GeneratedRegex(@"\btables?\s+of\s+contents\b|\bmarkdown\s+tables?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocTablePhraseRegex();

    [GeneratedRegex(@"\b(?:create|add|implement|define|extend)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreationVerbRegex();

    [GeneratedRegex(@"\b(?:table|tableextension|codeunit|page|pageextension|report|reportextension|query|xmlport|enum|enumextension|interface)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlObjectTypeRegex();

    private static bool IntroducesAlObject(string task)
    {
        var sanitized = DocumentationFileRegex().Replace(task, " ");
        sanitized = DocReportPhraseRegex().Replace(sanitized, " ");
        sanitized = DocTablePhraseRegex().Replace(sanitized, " ");

        return CreationVerbRegex().IsMatch(sanitized) && AlObjectTypeRegex().IsMatch(sanitized);
    }

    internal static async Task<WorkflowState?> ReadStateAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var state = NoahJson.Deserialize<WorkflowState>(json);
        if (state is null) return null;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (string.IsNullOrWhiteSpace(state.WorkflowId))
            state = state with { WorkflowId = LegacyWorkflowId(json) };
        if (string.IsNullOrWhiteSpace(state.CreatedOn))
            state = state with { CreatedOn = DateOnly.FromDateTime(File.GetLastWriteTimeUtc(path)).ToString("yyyy-MM-dd") };
        if (!root.TryGetProperty("specificationReview", out _) && state.Confirmed)
            state = state with { SpecificationReview = "approved" };
        if (!root.TryGetProperty("planConfirmed", out _) && state.Tasks.Count > 0)
        {
            var complete = state.Phase == "complete" || state.Tasks.All(task => task.Status == "complete");
            state = state with
            {
                PlanConfirmed = complete,
                PlanReview = complete ? "approved" : "pending",
                Phase = complete ? "complete" : "awaiting-plan-confirmation",
            };
        }
        return state;
    }

    private static bool CanArchive(WorkflowState state)
        => state.Phase is "complete" or "abandoned"
           || (state.Tasks.Count > 0 && state.Tasks.All(task => task.Status == "complete"));

    private static async Task<string> ArchiveWorkflowAsync(
        WorkflowState state,
        string root,
        CancellationToken ct)
    {
        var archivedState = state with { ArchivedOn = CurrentTimestamp() };
        var archiveName = $"{archivedState.CreatedOn}-{Slug(archivedState.Title)}-{ShortWorkflowId(archivedState.WorkflowId)}";
        var relativeArchivePath = Path.Combine(HistoryPath, archiveName);
        var archiveDirectory = Path.Combine(root, relativeArchivePath);
        Directory.CreateDirectory(archiveDirectory);

        await WriteStateAsync(archivedState, Path.Combine(archiveDirectory, "workflow.json"), ct).ConfigureAwait(false);
        if (!archivedState.IsSmallEdit)
        {
            await CopyOrRenderAsync(
                Path.Combine(root, SpecPath),
                Path.Combine(archiveDirectory, "extension-spec.md"),
                () => RenderSpec(archivedState), ct).ConfigureAwait(false);
            if (archivedState.Tasks.Count > 0 || File.Exists(Path.Combine(root, PlanPath)))
                await CopyOrRenderAsync(
                    Path.Combine(root, PlanPath),
                    Path.Combine(archiveDirectory, "implementation-plan.md"),
                    () => RenderPlan(archivedState), ct).ConfigureAwait(false);
        }

        var verification = Path.Combine(root, VerificationPath);
        if (File.Exists(verification))
            File.Copy(verification, Path.Combine(archiveDirectory, "verification-report.md"), overwrite: true);

        return relativeArchivePath;
    }

    private static async Task CopyOrRenderAsync(
        string source,
        string destination,
        Func<string> render,
        CancellationToken ct)
    {
        if (File.Exists(source))
        {
            File.Copy(source, destination, overwrite: true);
            return;
        }

        await File.WriteAllTextAsync(destination, render(), new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    private static string Slug(string title)
    {
        var slug = new StringBuilder();
        var separatorPending = false;
        foreach (var character in title.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                if (separatorPending && slug.Length > 0) slug.Append('-');
                slug.Append(character);
                separatorPending = false;
            }
            else
            {
                separatorPending = true;
            }

            if (slug.Length >= 60) break;
        }
        return slug.Length == 0 ? "workflow" : slug.ToString().TrimEnd('-');
    }

    private static string ShortWorkflowId(string workflowId)
        => workflowId[..Math.Min(8, workflowId.Length)];

    internal static async Task WriteStateAsync(WorkflowState state, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Replacing the file in one step means a crash cannot leave half of it.
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, NoahJson.Serialize(state) + Environment.NewLine, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    private static async Task WriteStateAndDocumentsAsync(
        WorkflowState state,
        string root,
        string stateFile,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
        await WriteStateAsync(state, stateFile, ct).ConfigureAwait(false);
        if (state.IsSmallEdit)
        {
            DeleteIfExists(Path.Combine(root, SpecPath));
            DeleteIfExists(Path.Combine(root, PlanPath));
            return;
        }

        Directory.CreateDirectory(Path.Combine(root, "Docs"));
        await File.WriteAllTextAsync(Path.Combine(root, SpecPath), RenderSpec(state), new UTF8Encoding(false), ct).ConfigureAwait(false);
        var planFile = Path.Combine(root, PlanPath);
        if (state.Tasks.Count > 0)
            await File.WriteAllTextAsync(planFile, RenderPlan(state), new UTF8Encoding(false), ct).ConfigureAwait(false);
        else if (File.Exists(planFile))
            File.Delete(planFile);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private static string RenderSpec(WorkflowState state)
    {
        var text = new StringBuilder();
        AppendDocumentMetadata(text, state);
        text.AppendLine($"# {state.Title} specification")
            .AppendLine()
            .AppendLine($"**Status:** {SpecificationStatus(state)}")
            .AppendLine()
            .AppendLine("## Original request")
            .AppendLine()
            .AppendLine(state.Prompt)
            .AppendLine();
        if (state.Questions.Count > 0)
        {
            text.AppendLine("## Clarification questions").AppendLine();
            for (var i = 0; i < state.Questions.Count; i++) text.AppendLine($"{i + 1}. {state.Questions[i]}");
            text.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(state.Clarifications))
            text.AppendLine("## Clarifications").AppendLine().AppendLine(state.Clarifications).AppendLine();
        if (!string.IsNullOrWhiteSpace(state.Specification))
            text.AppendLine(state.Confirmed ? "## Approved scope" : "## Proposed scope")
                .AppendLine().AppendLine(state.Specification).AppendLine();
        if (!string.IsNullOrWhiteSpace(state.AbandonmentReason))
            text.AppendLine("## Abandonment").AppendLine()
                .AppendLine(state.AbandonmentReason).AppendLine();
        return text.ToString();
    }

    private static string RenderPlan(WorkflowState state)
    {
        var text = new StringBuilder();
        AppendDocumentMetadata(text, state);
        text.AppendLine("# Implementation plan")
            .AppendLine()
            .AppendLine($"**Status:** {PlanStatus(state)}")
            .AppendLine();
        foreach (var task in state.Tasks)
        {
            var check = task.Status == "complete" ? "x" : " ";
            var suffix = task.Status == "in_progress" ? " — **in progress**" : string.Empty;
            text.AppendLine($"- [{check}] {task.Number}. {task.Title}{suffix}");
        }
        return text.ToString();
    }

    private static void AppendDocumentMetadata(StringBuilder text, WorkflowState state)
    {
        if (state.Authoring is not { IsComplete: true } authoring) return;

        text.AppendLine("<!--")
            .AppendLine($"  Author:       {authoring.DeveloperName} <{authoring.DeveloperEmail}>")
            .AppendLine($"  Created:      {state.CreatedOn}")
            .AppendLine($"  Last Updated: {state.UpdatedOn}")
            .AppendLine($"  Updated By:   {authoring.DeveloperName} <{authoring.DeveloperEmail}>")
            .AppendLine("-->")
            .AppendLine();
    }

    private static string CurrentDate() => DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");

    private static string CurrentTimestamp() => DateTimeOffset.UtcNow.ToString("O");

    private static string NewWorkflowId() => Guid.NewGuid().ToString("N");

    public static string ResolveStatePath(string root)
    {
        var primary = Path.Combine(root, StatePath);
        if (File.Exists(primary)) return primary;
        var legacy = Path.Combine(root, LegacyStatePath);
        if (File.Exists(legacy)) return legacy;
        return primary;
    }

    internal static string WorkBranchName(string scope, string workflowId)
        => $"noah/{Slug(scope)}-{ShortWorkflowId(workflowId)}";

    private static string LegacyWorkflowId(string serializedState)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serializedState)))
            .ToLowerInvariant()[..32];

    private static IReadOnlyList<string> Strings(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : Array.Empty<string>();

    private static long? ContextWindow(JsonElement arguments)
        => arguments.TryGetProperty("contextWindowTokens", out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt64(out var tokens)
            ? Math.Max(128_000, tokens)
            : null;

    private static long ApplyContextWindow(ToolContext context, long requestedTokens)
    {
        var control = context.Services?.GetService(typeof(IContextWindowControl)) as IContextWindowControl;
        return control?.IncreaseTo(requestedTokens) ?? requestedTokens;
    }

    private static ToolResult MissingWorkflow() => ToolResult.Fail("No Business Central workflow exists. Initialize it first.");

    private static string SpecificationStatus(WorkflowState state)
        => state.Phase == "abandoned" ? "Abandoned" : state.Confirmed ? "Confirmed" : state.SpecificationReview switch
        {
            "changes_requested" => "Changes requested",
            "approved" => "Reviewed",
            _ => "Draft — awaiting review",
        };

    private static string PlanStatus(WorkflowState state)
        => state.Phase switch
        {
            "abandoned" => "Abandoned",
            "complete" => "Complete",
            _ => state.PlanConfirmed ? "Confirmed" : "Awaiting review",
        };

    private static ToolResult Result(
        WorkflowState state,
        string root,
        string? archivedPath = null,
        AlRepositorySyncResult? repositorySync = null,
        AlTaskCommit? commit = null,
        IEnumerable<DocumentationEvidence>? documentation = null) => ToolResult.Ok(new
    {
        workflow = "business-central",
        state.WorkflowId,
        state.Title,
        state.CreatedOn,
        state.Phase,
        state.Confirmed,
        state.SpecificationReview,
        state.PlanConfirmed,
        state.PlanReview,
        state.ContextWindowTokens,
        state.Repository,
        state.BaseBranch,
        state.BaseRevision,
        state.Branch,
        state.IsSmallEdit,
        state.ValidationReceiptIds,
        specPath = state.IsSmallEdit ? null : Path.Combine(root, SpecPath),
        planPath = !state.IsSmallEdit && state.Tasks.Count > 0 ? Path.Combine(root, PlanPath) : null,
        archivedPath = archivedPath is null ? null : Path.Combine(root, archivedPath),
        repositorySync = repositorySync is not { Required: true } ? null : new
        {
            repositorySync.Repository,
            repositorySync.BaseBranch,
            repositorySync.Branch,
            repositorySync.Upstream,
            repositorySync.Revision,
            repositorySync.Message,
        },
        tasks = state.Tasks,
        commit,
        // Pages fetched in earlier conversations can still be cited; their text is in the evidence folder.
        documentationEvidence = documentation?.Where(item => item.Kind == "fetch")
            .OrderBy(item => item.RetrievedAtUtc)
            .Select(item => new { item.Id, item.Title, item.Url }).ToList() is { Count: > 0 } pages ? pages : null,
    });

    internal sealed record WorkflowState
    {
        public string WorkflowId { get; init; } = string.Empty;
        public string Title { get; init; } = "Business Central Extension";
        public string Prompt { get; init; } = string.Empty;
        public string? Repository { get; init; }
        public string? BaseBranch { get; init; }
        public string? BaseRevision { get; init; }
        public string? Branch { get; init; }
        public bool IsSmallEdit { get; init; }
        public bool DocumentationBaselineCaptured { get; init; }
        public string? ReadmeBaselineHash { get; init; }
        public string? ChangelogBaselineHash { get; init; }
        public IReadOnlyList<string> Questions { get; init; } = Array.Empty<string>();
        public string? Clarifications { get; init; }
        public string? Specification { get; init; }
        public bool Confirmed { get; init; }
        public string SpecificationReview { get; init; } = "pending";
        public string? SpecificationFeedback { get; init; }
        public bool PlanConfirmed { get; init; }
        public string PlanReview { get; init; } = "pending";
        public string? PlanFeedback { get; init; }
        public string Phase { get; init; } = "clarifying";
        public long ContextWindowTokens { get; init; } = DefaultContextWindowTokens;
        public BusinessCentralAuthoringOptions? Authoring { get; init; }
        public string? CreatedOn { get; init; }
        public string? UpdatedOn { get; init; }
        public string? AbandonmentReason { get; init; }
        public string? AbandonedOn { get; init; }
        public string? ArchivedOn { get; init; }
        public IReadOnlyList<string> ValidationReceiptIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<WorkflowTask> Tasks { get; init; } = Array.Empty<WorkflowTask>();
    }

    internal sealed record WorkflowTask(int Number, string Title, string Status, string? Summary = null)
    {
        public DateTimeOffset? StartedAt { get; init; }

        /// <summary>From start to completion, including any wait for the user.</summary>
        public double? Seconds { get; init; }
    }
}

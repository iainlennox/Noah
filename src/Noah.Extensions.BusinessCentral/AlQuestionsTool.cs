using System.Diagnostics;
using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Presents bounded clarification questions through the active UI.</summary>
public sealed class AlQuestionsTool : ITool
{
    internal const string SpecificationReviewPrompt = "Does Docs/extension-spec.md accurately describe the extension to build?";
    internal const string SpecificationFeedbackPrompt = "What should be changed in the specification?";
    internal const string PlanReviewPrompt = "Is Docs/implementation-plan.md the right sequence for implementing the confirmed specification?";
    internal const string PlanFeedbackPrompt = "What should be changed in the implementation plan?";

    private readonly SpecificationOpener _openSpecification;

    internal delegate Task<bool> SpecificationOpener(string path, CancellationToken ct);

    public AlQuestionsTool() : this(TryOpenInRunningVsCodeAsync)
    {
    }

    internal AlQuestionsTool(SpecificationOpener openSpecification)
    {
        _openSpecification = openSpecification;
    }

    public ToolSchema Schema { get; } = new(
        "al_questions",
        "Presents Business Central clarification, document-review and feedback questions through the interactive UI.",
        AlToolSupport.Schema("Ask structured clarification or document-review questions.",
            """
            {"questions":{"type":"array","minItems":1,"maxItems":5,"items":{"type":"object","properties":{
               "id":{"type":"string","description":"Stable answer identifier."},
               "prompt":{"type":"string","description":"Question shown to the user."},
               "options":{"type":"array","minItems":2,"maxItems":10,"items":{"type":"string"},"description":"Selectable choices. Omit only for free-text answers."},
               "defaultValue":{"type":"string","description":"Optional default for a free-text answer."}
             },"required":["id","prompt"],"additionalProperties":false}}}
            """, "questions"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            if (!arguments.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
                return ToolResult.Fail("The 'questions' array is required.");
            var items = questions.EnumerateArray().ToList();
            if (items.Count is < 1 or > 5) return ToolResult.Fail("Ask between one and five questions at a time.");

            var answers = new List<object>();
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var id = RequiredString(item, "id");
                var prompt = RequiredString(item, "prompt");
                if (id is null || prompt is null) return ToolResult.Fail("Every question requires non-empty 'id' and 'prompt' values.");

                string answer;
                var options = Strings(item, "options");
                if (options.Count > 0)
                {
                    if (options.Count is < 2 or > 10) return ToolResult.Fail($"Question '{id}' must provide between two and ten options.");
                    var statePath = Path.Combine(context.WorkingDirectory, AlWorkflowTool.StatePath);
                    var workflow = prompt is SpecificationReviewPrompt or PlanReviewPrompt
                        ? await AlWorkflowTool.ReadStateAsync(statePath, ct).ConfigureAwait(false)
                        : null;
                    var review = ReviewFor(prompt, options, workflow);
                    if (review != ReviewDocument.None)
                    {
                        if (!context.UserInterface.IsInteractive)
                            return ToolResult.Fail("Specification and plan approval require an interactive user review.");
                        await OpenDocumentForReviewAsync(context, review, ct).ConfigureAwait(false);
                    }
                    answer = await context.UserInterface.SelectAsync(prompt, options, ct).ConfigureAwait(false);
                    if (review != ReviewDocument.None && workflow is not null)
                        await RecordReviewDecisionAsync(workflow, review, answer, statePath, ct).ConfigureAwait(false);
                }
                else
                {
                    var statePath = Path.Combine(context.WorkingDirectory, AlWorkflowTool.StatePath);
                    var workflow = prompt is SpecificationFeedbackPrompt or PlanFeedbackPrompt
                        ? await AlWorkflowTool.ReadStateAsync(statePath, ct).ConfigureAwait(false)
                        : null;
                    var feedback = FeedbackFor(prompt, workflow);
                    if (feedback != ReviewDocument.None && !context.UserInterface.IsInteractive)
                        return ToolResult.Fail("Document-review feedback requires interactive user input.");
                    answer = await context.UserInterface.InputAsync(
                        prompt,
                        item.TryGetProperty("defaultValue", out var defaultValue) ? defaultValue.GetString() : null,
                        ct).ConfigureAwait(false);
                    if (feedback != ReviewDocument.None && workflow is not null)
                    {
                        if (string.IsNullOrWhiteSpace(answer))
                            return ToolResult.Fail("Describe the requested document changes before continuing.");
                        await RecordFeedbackAsync(workflow, feedback, answer, statePath, ct).ConfigureAwait(false);
                    }
                }
                answers.Add(new { id, question = prompt, answer });
            }

            return ToolResult.Ok(new { answers });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return ToolResult.Fail($"Could not ask clarification questions: {ex.Message}");
        }
    }

    private static string? RequiredString(JsonElement item, string property)
        => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> Strings(JsonElement item, string property)
        => item.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : Array.Empty<string>();

    private async Task OpenDocumentForReviewAsync(
        ToolContext context,
        ReviewDocument document,
        CancellationToken ct)
    {
        var relativePath = document == ReviewDocument.Specification
            ? AlWorkflowTool.SpecPath
            : AlWorkflowTool.PlanPath;
        var path = Path.Combine(context.WorkingDirectory, relativePath);
        if (!File.Exists(path)) return;

        var opened = await _openSpecification(path, ct).ConfigureAwait(false);
        var message = opened
            ? $"Opened {relativePath} in VS Code for review. Return here when you are ready to confirm."
            : $"VS Code is not running. Review {relativePath} manually before confirming.";
        await context.UserInterface.NotifyAsync(message, ct).ConfigureAwait(false);
    }

    private static ReviewDocument ReviewFor(
        string prompt,
        IReadOnlyList<string> options,
        AlWorkflowTool.WorkflowState? state)
    {
        if (state is null || !options.Any(IsRequestChanges)) return ReviewDocument.None;
        if (prompt == SpecificationReviewPrompt
            && state.Phase == "awaiting-confirmation"
            && options.Any(x => x.StartsWith("Confirm specification", StringComparison.OrdinalIgnoreCase)))
            return ReviewDocument.Specification;
        if (prompt == PlanReviewPrompt
            && state.Phase == "awaiting-plan-confirmation"
            && options.Any(x => x.StartsWith("Confirm implementation plan", StringComparison.OrdinalIgnoreCase)))
            return ReviewDocument.Plan;
        return ReviewDocument.None;
    }

    private static async Task RecordReviewDecisionAsync(
        AlWorkflowTool.WorkflowState state,
        ReviewDocument document,
        string answer,
        string statePath,
        CancellationToken ct)
    {
        var approved = document switch
        {
            ReviewDocument.Specification => answer.StartsWith("Confirm specification", StringComparison.OrdinalIgnoreCase),
            ReviewDocument.Plan => answer.StartsWith("Confirm implementation plan", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        var changesRequested = IsRequestChanges(answer);
        if (!approved && !changesRequested) return;

        state = document switch
        {
            ReviewDocument.Specification => state with
            {
                SpecificationReview = approved ? "approved" : "changes_requested",
                SpecificationFeedback = null,
                Phase = approved ? state.Phase : "specification-changes-requested",
            },
            ReviewDocument.Plan => state with
            {
                PlanReview = approved ? "approved" : "changes_requested",
                PlanFeedback = null,
                Phase = approved ? state.Phase : "plan-changes-requested",
            },
            _ => state,
        };
        await AlWorkflowTool.WriteStateAsync(state, statePath, ct).ConfigureAwait(false);
    }

    private static ReviewDocument FeedbackFor(string prompt, AlWorkflowTool.WorkflowState? state)
    {
        if (prompt == SpecificationFeedbackPrompt && state?.Phase == "specification-changes-requested")
            return ReviewDocument.Specification;
        if (prompt == PlanFeedbackPrompt && state?.Phase == "plan-changes-requested")
            return ReviewDocument.Plan;
        return ReviewDocument.None;
    }

    private static async Task RecordFeedbackAsync(
        AlWorkflowTool.WorkflowState state,
        ReviewDocument document,
        string feedback,
        string statePath,
        CancellationToken ct)
    {
        state = document switch
        {
            ReviewDocument.Specification => state with { SpecificationFeedback = feedback },
            ReviewDocument.Plan => state with { PlanFeedback = feedback },
            _ => state,
        };
        await AlWorkflowTool.WriteStateAsync(state, statePath, ct).ConfigureAwait(false);
    }

    private static bool IsRequestChanges(string option)
        => option.Contains("Request changes", StringComparison.OrdinalIgnoreCase);

    private enum ReviewDocument { None, Specification, Plan }

    private static async Task<bool> TryOpenInRunningVsCodeAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var executable = Environment.GetEnvironmentVariable("NOAH_VSCODE")
            ?? Environment.GetEnvironmentVariable("IRL_VSCODE");
        if (string.IsNullOrWhiteSpace(executable)) executable = "code";
        if (!IsVsCodeRunning(executable)) return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--reuse-window");
        startInfo.ArgumentList.Add("--goto");
        startInfo.ArgumentList.Add(path);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) return false;
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsVsCodeRunning(string executable)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TERM_PROGRAM"), "vscode", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VSCODE_IPC_HOOK_CLI")))
            return true;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "code", "Code", "code-insiders", "codium", "code-oss",
            Path.GetFileNameWithoutExtension(executable),
        };

        try
        {
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (names.Contains(process.ProcessName)) return true;
                    }
                    catch (InvalidOperationException)
                    {
                        // The process exited while the process table was being inspected.
                    }
                }
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }

        return false;
    }
}

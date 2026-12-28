using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin.Tasks;

/// <summary>
/// Lets the model report the active task as finished. Registered only while a task
/// list is running, so it costs nothing in other conversations.
/// </summary>
public sealed class TaskCompleteTool(TaskRun run) : ITool
{
    public const string Name = "task_complete";

    public ToolSchema Schema { get; } = new(
        Name,
        "Reports the current task as finished. Noah runs the project check and ticks the task only if it passes.",
        ToolSchemaBuilder.Schema(
            "Complete the current task.",
            """
            {"summary":{"type":"string","description":"At most 80 words. Start with what later tasks need to know (names, files, helpers to reuse), then what was built."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var summary = ToolSchemaBuilder.GetOptional(arguments, "summary")?.Trim();
            var completion = await run.CompleteAsync(summary, ct, reusePassedCheck: true).ConfigureAwait(false);
            // The summary is already the closing message, so the model is not asked for another.
            return completion.Completed
                ? ToolResult.Finish(completion.Message, string.IsNullOrEmpty(summary) ? completion.Message : summary)
                : ToolResult.Fail(completion.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Fail($"The task file could not be updated: {ex.Message}");
        }
    }
}

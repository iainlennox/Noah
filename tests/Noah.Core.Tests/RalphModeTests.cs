using Noah.Cli;

namespace Noah.Core.Tests;

public sealed class RalphModeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"irl-ralph-{Guid.NewGuid():N}");

    public RalphModeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public void WorkflowSnapshot_SelectsInProgressBeforePendingTask()
    {
        var path = WriteWorkflow(
            """
            {
              "confirmed": true,
              "planConfirmed": true,
              "phase": "implementing",
              "tasks": [
                { "number": 1, "title": "Finished", "status": "complete" },
                { "number": 2, "title": "Current", "status": "in_progress" },
                { "number": 3, "title": "Later", "status": "pending" }
              ]
            }
            """);

        var workflow = RalphWorkflowSnapshot.Read(path);

        Assert.True(workflow.Confirmed);
        Assert.True(workflow.PlanConfirmed);
        Assert.False(workflow.IsComplete);
        Assert.Equal(2, workflow.CurrentTask?.Number);
        Assert.Equal("Current", workflow.CurrentTask?.Title);
    }

    [Fact]
    public void WorkflowSnapshot_RecognizesCompletedTasks()
    {
        var path = WriteWorkflow(
            """
            {
              "confirmed": true,
              "planConfirmed": true,
              "phase": "implementing",
              "tasks": [
                { "number": 1, "title": "Finished", "status": "complete" }
              ]
            }
            """);

        Assert.True(RalphWorkflowSnapshot.Read(path).IsComplete);
    }

    [Fact]
    public void WorkspaceFingerprint_IgnoresSessionButDetectsSourceChanges()
    {
        Directory.CreateDirectory(Path.Combine(_directory, ".irl"));
        var source = Path.Combine(_directory, "Example.al");
        File.WriteAllText(source, "codeunit 50100 Example { }");
        var first = RalphMode.WorkspaceFingerprint(_directory);

        File.WriteAllText(Path.Combine(_directory, ".irl", "session.json"), "session change");
        var sessionChanged = RalphMode.WorkspaceFingerprint(_directory);
        File.AppendAllText(source, Environment.NewLine);
        var sourceChanged = RalphMode.WorkspaceFingerprint(_directory);

        Assert.Equal(first, sessionChanged);
        Assert.NotEqual(first, sourceChanged);
    }

    private string WriteWorkflow(string json)
    {
        var path = Path.Combine(_directory, "workflow.json");
        File.WriteAllText(path, json);
        return path;
    }
}

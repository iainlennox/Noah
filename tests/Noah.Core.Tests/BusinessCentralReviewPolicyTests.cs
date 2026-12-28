using System.Text.Json;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;

namespace Noah.Core.Tests;

public sealed class BusinessCentralReviewPolicyTests
{
    private readonly BusinessCentralReviewPolicy _policy = new();

    [Fact]
    public async Task DirectFileWrite_IsRoutedToVsCodeReview()
    {
        var original = Args("fs_write", """{"path":"src/Example.al","content":"code","overwrite":true}""");

        var result = await _policy.EvaluateAsync(original, CancellationToken.None);

        Assert.Equal("vscode_review", result.ToolName);
        Assert.Equal("src/Example.al", result.Arguments.GetProperty("path").GetString());
        Assert.Equal("code", result.Arguments.GetProperty("content").GetString());
        Assert.False(result.Arguments.TryGetProperty("overwrite", out _));
    }

    [Fact]
    public async Task ScaffoldedProject_BlocksAlObjectOutsideMatchingFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"irl-review-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "tables"));
        Directory.CreateDirectory(Path.Combine(root, "src", "pages"));
        Directory.CreateDirectory(Path.Combine(root, "src", "codeunits"));
        try
        {
            var policy = new BusinessCentralReviewPolicy(root);

            var result = await policy.EvaluateAsync(
                Args("vscode_review", """{"path":"Example.al","content":"codeunit 50100 Example { }"}"""),
                CancellationToken.None);

            Assert.Equal("guard_blocked", result.ToolName);
            Assert.Contains("src/codeunits/", result.Arguments.GetProperty("reason").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ScaffoldedProject_AllowsAlObjectInMatchingFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"irl-review-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "tables"));
        Directory.CreateDirectory(Path.Combine(root, "src", "pages"));
        Directory.CreateDirectory(Path.Combine(root, "src", "codeunits"));
        try
        {
            var policy = new BusinessCentralReviewPolicy(root);

            var result = await policy.EvaluateAsync(
                Args("vscode_review", """{"path":"src/codeunits/Example.Codeunit.al","content":"codeunit 50100 Example { }"}"""),
                CancellationToken.None);

            Assert.Equal("vscode_review", result.ToolName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("sed -i 's/Old/New/' src/Example.al")]
    [InlineData("printf new > src/Example.al")]
    [InlineData("cp /tmp/Example.al src/Example.al")]
    [InlineData("git checkout -- src/Example.al")]
    public async Task ShellFileMutation_IsBlocked(string command)
    {
        var result = await _policy.EvaluateAsync(
            Args("shell_exec", JsonSerializer.Serialize(new { command })), CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("vscode_review", result.Arguments.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("rg -n Caption src")]
    [InlineData("git diff --check")]
    [InlineData("dotnet test --no-restore")]
    public async Task ReadOnlyOrValidationShellCommand_IsAllowed(string command)
    {
        var original = Args("shell_exec", JsonSerializer.Serialize(new { command }));

        var result = await _policy.EvaluateAsync(original, CancellationToken.None);

        Assert.Equal("shell_exec", result.ToolName);
    }

    [Fact]
    public async Task DedicatedToolWrite_IsNotIntercepted()
    {
        var original = Args("al_audit", "{}");

        var result = await _policy.EvaluateAsync(original, CancellationToken.None);

        Assert.Equal("al_audit", result.ToolName);
    }

    [Fact]
    public async Task DisabledPolicy_DoesNotInterceptFileWrite()
    {
        _policy.Enabled = false;
        var original = Args("fs_write", """{"path":"src/Example.al","content":"code"}""");

        var result = await _policy.EvaluateAsync(original, CancellationToken.None);

        Assert.Equal("fs_write", result.ToolName);
    }

    [Fact]
    public async Task ActiveWorkflow_BlocksReviewedWriteFromWrongBranch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"noah-review-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, AlWorkflowTool.StatePath))!);
        File.WriteAllText(Path.Combine(root, AlWorkflowTool.StatePath),
            """
            {"workflowId":"workflow","title":"Change","prompt":"Change it","branch":"noah/change-12345678","phase":"implementing"}
            """);
        try
        {
            var policy = new BusinessCentralReviewPolicy(
                root,
                (_, _, _) => Task.FromResult(new AlWorkBranchValidation(
                    false, "main", "Check out branch 'noah/change-12345678' before changing files.")));

            var result = await policy.EvaluateAsync(
                Args("vscode_review", """{"path":"Example.al","content":"codeunit 50100 Example { }"}"""),
                CancellationToken.None);

            Assert.Equal("guard_blocked", result.ToolName);
            Assert.Contains("noah/change-12345678", result.Arguments.GetProperty("reason").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyActiveWorkflow_BlocksReviewedWriteFromWrongBranch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"noah-review-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, AlWorkflowTool.LegacyStatePath))!);
        File.WriteAllText(Path.Combine(root, AlWorkflowTool.LegacyStatePath),
            """
            {"workflowId":"workflow","title":"Change","prompt":"Change it","branch":"irl/change-12345678","phase":"implementing"}
            """);
        try
        {
            var policy = new BusinessCentralReviewPolicy(
                root,
                (_, _, _) => Task.FromResult(new AlWorkBranchValidation(
                    false, "main", "Check out branch 'irl/change-12345678' before changing files.")));

            var result = await policy.EvaluateAsync(
                Args("vscode_review", """{"path":"Example.al","content":"codeunit 50100 Example { }"}"""),
                CancellationToken.None);

            Assert.Equal("guard_blocked", result.ToolName);
            Assert.Contains("irl/change-12345678", result.Arguments.GetProperty("reason").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ToolCallArgs Args(string tool, string arguments)
        => new(tool, NoahJson.Parse(arguments), null!);
}

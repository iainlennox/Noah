using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Records host-observed automated validation or interactive user-attested manual validation.</summary>
public sealed class AlValidationTool : ITool
{
    private readonly VerificationEvidenceStore _evidence;

    public AlValidationTool() : this(new VerificationEvidenceStore())
    {
    }

    internal AlValidationTool(VerificationEvidenceStore evidence)
    {
        _evidence = evidence;
    }

    public ToolSchema Schema { get; } = new(
        "al_validate",
        "Runs a supported test runner or records an interactively confirmed manual check as source-bound validation evidence.",
        AlToolSupport.Schema("Create a host-attested Business Central validation receipt.",
            """
            {"action":{"type":"string","enum":["run","confirm_manual"]},
             "project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "description":{"type":"string","description":"Specific behavior or scenario being validated."},
             "runner":{"type":"string","enum":["dotnet-test","npm-test","pnpm-test","yarn-test","pytest"],"description":"Supported host-run test runner; required by run."},
             "arguments":{"type":"array","maxItems":50,"items":{"type":"string"},"description":"Additional arguments passed directly to the selected runner without a shell."},
             "timeoutMs":{"type":"integer","description":"Timeout in milliseconds. Defaults to 120000 and is capped at 1800000."}}
            """, "action", "description"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var action = AlToolSupport.String(arguments, "action")?.ToLowerInvariant();
            var description = AlToolSupport.String(arguments, "description");
            if (string.IsNullOrWhiteSpace(action)) return ToolResult.Fail("The 'action' argument is required.");
            if (string.IsNullOrWhiteSpace(description)) return ToolResult.Fail("The 'description' argument is required.");
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));

            return action switch
            {
                "run" => await RunAsync(project, description, arguments, ct).ConfigureAwait(false),
                "confirm_manual" => await ConfirmManualAsync(context, project, description, ct).ConfigureAwait(false),
                _ => ToolResult.Fail($"Unknown validation action '{action}'."),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                   or Win32Exception or JsonException or ArgumentException)
        {
            return ToolResult.Fail($"Could not record Business Central validation: {ex.Message}");
        }
    }

    private async Task<ToolResult> ConfirmManualAsync(
        ToolContext context,
        string project,
        string description,
        CancellationToken ct)
    {
        if (!context.UserInterface.IsInteractive)
            return ToolResult.Fail("Manual validation requires an interactive user confirmation.");
        var confirmed = await context.UserInterface.ConfirmAsync(
            $"Confirm that you personally completed this validation successfully: {description}", ct).ConfigureAwait(false);
        if (!confirmed) return ToolResult.Fail("The developer did not confirm the manual validation.");

        var receipt = new ValidationReceipt(
            $"validation-{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow,
            project,
            "manual",
            description,
            null,
            null,
            true,
            "Confirmed interactively by the developer.",
            string.Empty,
            VerificationEvidenceStore.HashProjectInputs(project));
        await _evidence.RecordValidationAsync(project, receipt, ct).ConfigureAwait(false);
        return Result(receipt, project);
    }

    private async Task<ToolResult> RunAsync(
        string project,
        string description,
        JsonElement arguments,
        CancellationToken ct)
    {
        var runner = AlToolSupport.String(arguments, "runner")?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(runner)) return ToolResult.Fail("The 'runner' argument is required by run.");
        var (executable, prefix) = runner switch
        {
            "dotnet-test" => ("dotnet", new[] { "test" }),
            "npm-test" => ("npm", new[] { "test" }),
            "pnpm-test" => ("pnpm", new[] { "test" }),
            "yarn-test" => ("yarn", new[] { "test" }),
            "pytest" => ("pytest", Array.Empty<string>()),
            _ => throw new ArgumentException($"Unsupported validation runner '{runner}'."),
        };
        var extra = Strings(arguments, "arguments");
        if (extra.Count > 50) return ToolResult.Fail("At most fifty validation arguments are allowed.");
        var commandArguments = prefix.Concat(extra).ToArray();
        var timeoutMs = Math.Clamp(AlToolSupport.Int(arguments, "timeoutMs", 120_000), 1_000, 1_800_000);
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = project,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in commandArguments) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        process.Start();
        string stdout;
        string stderr;
        int? exitCode;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(timeoutMs);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                stdout = Truncate((await stdoutTask.ConfigureAwait(false)).Trim(), 8_000);
                stderr = Truncate((await stderrTask.ConfigureAwait(false)).Trim(), 8_000);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
                stdout = string.Empty;
                stderr = $"Validation timed out after {timeoutMs}ms.";
                exitCode = null;
            }
        }

        var receipt = new ValidationReceipt(
            $"validation-{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow,
            project,
            "automated",
            description,
            string.Join(' ', new[] { executable }.Concat(commandArguments).Select(Quote)),
            exitCode,
            exitCode == 0,
            stdout,
            stderr,
            VerificationEvidenceStore.HashProjectInputs(project));
        await _evidence.RecordValidationAsync(project, receipt, CancellationToken.None).ConfigureAwait(false);
        return Result(receipt, project);
    }

    private static ToolResult Result(ValidationReceipt receipt, string project) => ToolResult.Ok(new
    {
        validationReceiptId = receipt.Id,
        receipt.Kind,
        receipt.Description,
        receipt.Command,
        receipt.ExitCode,
        receipt.Succeeded,
        receipt.StandardOutput,
        receipt.StandardError,
        receipt.SourceHash,
        receipt = Path.Combine(project, VerificationEvidenceStore.EvidenceDirectory, receipt.Id + ".json"),
    });

    private static IReadOnlyList<string> Strings(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : Array.Empty<string>();

    private static string Quote(string value)
        => value.Any(char.IsWhiteSpace) ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : value;

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + Environment.NewLine + "... output truncated ...";
}

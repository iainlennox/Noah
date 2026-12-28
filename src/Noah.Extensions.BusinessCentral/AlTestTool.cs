using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

internal sealed record AlTestProcessResult(int? ExitCode, string StandardOutput, string StandardError, bool TimedOut);
internal delegate Task<AlTestProcessResult> AlTestProcessRunner(ProcessStartInfo startInfo, int timeoutMs, CancellationToken ct);

/// <summary>Runs AL test codeunits against an explicitly configured non-production Business Central environment.</summary>
public sealed class AlTestTool : ITool
{
    private readonly VerificationEvidenceStore _evidence;
    private readonly AlTestProcessRunner _runner;
    private readonly string _bridgeDirectory;

    public AlTestTool()
        : this(new VerificationEvidenceStore(), RunProcessAsync,
            Path.Combine(Path.GetTempPath(), "noah-vscode-bridge"))
    {
    }

    internal AlTestTool(VerificationEvidenceStore evidence)
        : this(evidence, RunProcessAsync, Path.Combine(Path.GetTempPath(), "noah-vscode-bridge"))
    {
    }

    internal AlTestTool(
        VerificationEvidenceStore evidence,
        AlTestProcessRunner runner,
        string bridgeDirectory)
    {
        _evidence = evidence;
        _runner = runner;
        _bridgeDirectory = bridgeDirectory;
    }

    public ToolSchema Schema { get; } = new(
        "al_test",
        "Runs Business Central AL test codeunits with Microsoft altool, records validation evidence with source-binding status, and sends results to the Noah VS Code extension.",
        AlToolSupport.Schema("Run selected AL tests against a configured sandbox or on-premises test environment. Publishing requires interactive confirmation.",
            """
            {"project":{"type":"string","description":"Test project directory or app.json. Auto-detected when omitted."},
             "sourceProject":{"type":"string","description":"Application project whose source is being validated. Defaults to project."},
             "description":{"type":"string","description":"Behavior or scenario being validated."},
             "alToolPath":{"type":"string","description":"Path to altool/altool.exe/altool.dll. Falls back to AL_TOOL_PATH or the installed AL extension."},
             "codeunitId":{"type":"integer","minimum":1,"description":"Single test codeunit ID. Mutually exclusive with testGroups."},
             "testMethods":{"type":"array","maxItems":100,"items":{"type":"string"},"description":"Optional methods within codeunitId."},
             "testGroups":{"type":"array","maxItems":100,"items":{"type":"object","properties":{"codeunitId":{"type":"integer","minimum":1},"testMethods":{"type":"array","maxItems":100,"items":{"type":"string"}}},"required":["codeunitId"],"additionalProperties":false},"description":"Multiple codeunits and optional methods. Mutually exclusive with codeunitId."},
             "publishPackages":{"type":"array","maxItems":20,"items":{"type":"string"},"description":"Optional repository-contained .app packages to publish with Synchronize before testing. Requires interactive confirmation."},
             "company":{"type":"string","description":"Optional company override. Defaults to startupCompany in launch.json."},
             "timeoutMs":{"type":"integer","description":"Timeout per publish or test command. Defaults to 600000 and is capped at 1800000."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        string? groupsFile = null;
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var sourceProject = AlToolSupport.ResolveProject(
                context.WorkingDirectory, AlToolSupport.String(arguments, "sourceProject") ?? project);
            var selection = ParseSelection(arguments);
            var target = ReadNonProductionTarget(project);
            var alTool = AlMcpClient.ResolveAlTool(AlToolSupport.String(arguments, "alToolPath"));
            var timeoutMs = Math.Clamp(AlToolSupport.Int(arguments, "timeoutMs", 600_000), 1_000, 1_800_000);
            var packages = ResolvePackages(context.WorkingDirectory, project, arguments);
            var packageHashes = packages.ToDictionary(path => path, VerificationEvidenceStore.HashFile, StringComparer.Ordinal);
            var publishResults = new List<object>();

            if (packages.Count > 0)
            {
                if (!context.UserInterface.IsInteractive)
                    return ToolResult.Fail("Publishing AL packages requires interactive developer confirmation.");
                var confirmed = await context.UserInterface.ConfirmAsync(
                    $"Publish {packages.Count} AL package(s) with Synchronize to {target.DisplayName}, then run the selected tests?",
                    ct).ConfigureAwait(false);
                if (!confirmed) return ToolResult.Fail("The developer declined publishing the AL test packages.");

                foreach (var package in packages)
                {
                    var publish = BuildStartInfo(alTool, project, "publishapp");
                    publish.ArgumentList.Add(package);
                    publish.ArgumentList.Add("--project");
                    publish.ArgumentList.Add(project);
                    publish.ArgumentList.Add("--schemaupdatemode");
                    publish.ArgumentList.Add("Synchronize");
                    AddTargetArguments(publish, target, AlToolSupport.String(arguments, "company"));
                    var result = await _runner(publish, timeoutMs, ct).ConfigureAwait(false);
                    publishResults.Add(new
                    {
                        package,
                        artifactHash = packageHashes[package],
                        result.ExitCode,
                        result.TimedOut,
                        stdout = Truncate(result.StandardOutput, 8_000),
                        stderr = Truncate(result.StandardError, 8_000),
                    });
                    if (result.TimedOut || result.ExitCode != 0)
                    {
                        return await FinishAsync(
                            sourceProject, project, target, selection, alTool, packages, packageHashes,
                            publishResults, result, false, null,
                            AlToolSupport.String(arguments, "description") ?? "Run selected Business Central AL tests",
                            ct).ConfigureAwait(false);
                    }
                }
            }

            var test = BuildStartInfo(alTool, project, "runtests");
            if (selection.Groups.Count > 0)
            {
                groupsFile = Path.Combine(Path.GetTempPath(), $"noah-al-test-groups-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(groupsFile, NoahJson.Serialize(selection.Groups), new UTF8Encoding(false), ct)
                    .ConfigureAwait(false);
                test.ArgumentList.Add("--testgroups");
                test.ArgumentList.Add(groupsFile);
            }
            else
            {
                test.ArgumentList.Add(selection.CodeunitId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (selection.TestMethods.Count > 0)
                {
                    test.ArgumentList.Add("--testmethods");
                    test.ArgumentList.Add(string.Join(',', selection.TestMethods));
                }
            }
            test.ArgumentList.Add("--project");
            test.ArgumentList.Add(project);
            AddTargetArguments(test, target, AlToolSupport.String(arguments, "company"));
            var testResult = await _runner(test, timeoutMs, ct).ConfigureAwait(false);
            var sourceBindingVerified = packages.Count > 0
                && PublishedCurrentBuild(sourceProject, packages, packageHashes)
                && (string.Equals(sourceProject, project, StringComparison.OrdinalIgnoreCase)
                    || PublishedCurrentBuild(project, packages, packageHashes));
            return await FinishAsync(
                sourceProject, project, target, selection, alTool, packages, packageHashes,
                publishResults, testResult, sourceBindingVerified, TryParseJson(testResult.StandardOutput),
                AlToolSupport.String(arguments, "description") ?? "Run selected Business Central AL tests",
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                   or Win32Exception or JsonException or ArgumentException)
        {
            return ToolResult.Fail($"Could not run Business Central AL tests: {ex.Message}");
        }
        finally
        {
            if (groupsFile is not null)
                try { File.Delete(groupsFile); } catch { }
        }
    }

    private async Task<ToolResult> FinishAsync(
        string sourceProject,
        string testProject,
        AlTestTarget target,
        AlTestSelection selection,
        string alTool,
        IReadOnlyList<string> packages,
        IReadOnlyDictionary<string, string> packageHashes,
        IReadOnlyList<object> publishResults,
        AlTestProcessResult result,
        bool sourceBindingVerified,
        JsonElement? structuredResults,
        string description,
        CancellationToken ct)
    {
        var sourceHash = VerificationEvidenceStore.HashProjectInputs(sourceProject);
        var structuredFailure = structuredResults.HasValue
            && StructuredResultIndicatesFailure(structuredResults.Value);
        var succeeded = !result.TimedOut && result.ExitCode == 0 && !structuredFailure;
        var id = $"validation-{Guid.NewGuid():N}";
        var command = SelectionCommand(selection, testProject);
        var receipt = new ValidationReceipt(
            id,
            DateTimeOffset.UtcNow,
            sourceProject,
            "business-central-al-tests",
            description,
            command,
            result.ExitCode,
            succeeded,
            Truncate(result.StandardOutput, 16_000),
            Truncate(result.StandardError, 8_000),
            sourceHash)
        {
            SourceBindingVerified = sourceBindingVerified,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["runner"] = "Microsoft altool runtests",
                ["alTool"] = alTool,
                ["testProject"] = testProject,
                ["testProjectSourceHash"] = VerificationEvidenceStore.HashProjectInputs(testProject),
                ["target"] = target.DisplayName,
                ["publishedPackages"] = string.Join(';', packages.Select(path => Path.GetFileName(path))),
                ["publishedArtifactHashes"] = string.Join(';', packageHashes.Select(x => $"{Path.GetFileName(x.Key)}={x.Value}")),
            },
        };
        await _evidence.RecordValidationAsync(sourceProject, receipt, ct).ConfigureAwait(false);

        var payload = new
        {
            type = "al_test_result",
            token = Guid.NewGuid().ToString("N"),
            runId = id,
            workspace = BusinessCentralRepositoryScope.FindBoundary(sourceProject).Replace('\\', '/'),
            project = sourceProject.Replace('\\', '/'),
            testProject = testProject.Replace('\\', '/'),
            completedAt = receipt.CompletedAtUtc,
            description,
            target = target.DisplayName,
            succeeded,
            sourceBindingVerified,
            result.ExitCode,
            result.TimedOut,
            selection = new { selection.CodeunitId, selection.TestMethods, selection.Groups },
            publishResults,
            results = structuredResults,
            stdout = receipt.StandardOutput,
            stderr = receipt.StandardError,
            sourceHash,
        };
        var bridged = await PublishBridgeResultAsync(payload, ct).ConfigureAwait(false);

        return ToolResult.Ok(new
        {
            validationReceiptId = id,
            project = sourceProject,
            testProject,
            target = target.DisplayName,
            succeeded,
            sourceBindingVerified,
            result.ExitCode,
            result.TimedOut,
            selection = new { selection.CodeunitId, selection.TestMethods, selection.Groups },
            publishedPackages = packages.Select(path => new { path, artifactHash = packageHashes[path] }).ToList(),
            publishResults,
            results = structuredResults,
            stdout = receipt.StandardOutput,
            stderr = receipt.StandardError,
            vscodeResultPublished = bridged,
            receipt = Path.Combine(sourceProject, VerificationEvidenceStore.EvidenceDirectory, id + ".json"),
            note = sourceBindingVerified
                ? "The exact current build artifacts were published before this test run."
                : "The environment deployment was not proven to match the current source; this receipt does not count as current-source behavioral verification.",
        });
    }

    private static bool StructuredResultIndicatesFailure(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(StructuredResultIndicatesFailure);

        if (value.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var property in value.EnumerateObject())
        {
            var name = property.Name.ToLowerInvariant();
            var propertyValue = property.Value;
            if (name is "failed" or "failures" or "failedcount" or "failurecount")
            {
                if (propertyValue.ValueKind == JsonValueKind.Number
                    && propertyValue.TryGetInt64(out var count)
                    && count > 0)
                    return true;
                if (propertyValue.ValueKind == JsonValueKind.Array && propertyValue.GetArrayLength() > 0)
                    return true;
                if (propertyValue.ValueKind == JsonValueKind.True)
                    return true;
            }

            if (name is "success" or "succeeded"
                && propertyValue.ValueKind == JsonValueKind.False)
                return true;

            if (name is "status" or "outcome" or "result"
                && propertyValue.ValueKind == JsonValueKind.String
                && propertyValue.GetString() is { } status
                && (status.Equals("failed", StringComparison.OrdinalIgnoreCase)
                    || status.Equals("failure", StringComparison.OrdinalIgnoreCase)
                    || status.Equals("error", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (StructuredResultIndicatesFailure(propertyValue))
                return true;
        }

        return false;
    }

    private bool PublishedCurrentBuild(
        string project,
        IReadOnlyList<string> packages,
        IReadOnlyDictionary<string, string> packageHashes)
    {
        var build = _evidence.GetBuildReceipt(project);
        if (build?.Succeeded != true
            || !string.Equals(build.SourceHash, VerificationEvidenceStore.HashProjectInputs(project), StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(build.ArtifactHash)) return false;
        var output = Path.GetFullPath(build.Output);
        return packages.Any(package =>
            string.Equals(Path.GetFullPath(package), output, StringComparison.OrdinalIgnoreCase)
            && string.Equals(packageHashes[package], build.ArtifactHash, StringComparison.Ordinal));
    }

    private async Task<bool> PublishBridgeResultAsync(object payload, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_bridgeDirectory);
            var token = Guid.NewGuid().ToString("N");
            var pending = Path.Combine(_bridgeDirectory, $".test-result-{token}.tmp");
            var destination = Path.Combine(_bridgeDirectory, $"test-result-{token}.json");
            await File.WriteAllTextAsync(pending, NoahJson.Serialize(payload) + Environment.NewLine, new UTF8Encoding(false), ct)
                .ConfigureAwait(false);
            File.Move(pending, destination);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static AlTestSelection ParseSelection(JsonElement arguments)
    {
        int? codeunitId = arguments.TryGetProperty("codeunitId", out var id) && id.TryGetInt32(out var parsedId)
            ? parsedId
            : null;
        var methods = Strings(arguments, "testMethods", 100);
        var groups = new List<AlTestGroup>();
        if (arguments.TryGetProperty("testGroups", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray().Take(101))
            {
                if (!item.TryGetProperty("codeunitId", out var groupId) || !groupId.TryGetInt32(out var parsedGroupId) || parsedGroupId <= 0)
                    throw new ArgumentException("Every test group requires a positive codeunitId.");
                groups.Add(new AlTestGroup(parsedGroupId, Strings(item, "testMethods", 100)));
            }
        }
        if (groups.Count > 100) throw new ArgumentException("At most 100 test groups can be run at once.");
        if (codeunitId is not null && groups.Count > 0)
            throw new ArgumentException("Provide either codeunitId or testGroups, not both.");
        if (codeunitId is null && groups.Count == 0)
            throw new ArgumentException("Provide codeunitId or at least one testGroups entry.");
        if (codeunitId <= 0) throw new ArgumentException("codeunitId must be positive.");
        if (codeunitId is null && methods.Count > 0)
            throw new ArgumentException("testMethods requires codeunitId; put methods inside each testGroups entry otherwise.");
        return new AlTestSelection(codeunitId, methods, groups);
    }

    private static IReadOnlyList<string> ResolvePackages(
        string workingDirectory,
        string project,
        JsonElement arguments)
    {
        if (!arguments.TryGetProperty("publishPackages", out var values) || values.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var packages = new List<string>();
        foreach (var item in values.EnumerateArray().Take(21))
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new ArgumentException("Every publishPackages entry must be a non-empty path.");
            var path = BusinessCentralRepositoryScope.ResolveWithinBoundary(
                workingDirectory, Path.GetFullPath(item.GetString()!, project));
            if (!File.Exists(path) || !Path.GetExtension(path).Equals(".app", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Publish package '{path}' must be an existing .app file inside the repository.");
            packages.Add(path);
        }
        if (packages.Count > 20) throw new ArgumentException("At most 20 packages can be published at once.");
        return packages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static AlTestTarget ReadNonProductionTarget(string project)
    {
        var boundary = BusinessCentralRepositoryScope.FindBoundary(project);
        string? launchPath = null;
        for (var current = new DirectoryInfo(project); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, ".vscode", "launch.json");
            if (File.Exists(candidate)) { launchPath = candidate; break; }
            if (string.Equals(current.FullName, boundary, StringComparison.OrdinalIgnoreCase)) break;
        }
        if (launchPath is null)
            throw new InvalidOperationException("No .vscode/launch.json was found for the AL test project. Configure an online sandbox or local on-premises test target.");

        using var document = JsonDocument.Parse(File.ReadAllText(launchPath), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        if (!document.RootElement.TryGetProperty("configurations", out var configurations)
            || configurations.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("launch.json contains no AL configurations.");
        var configuration = configurations.EnumerateArray().FirstOrDefault(item =>
            item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString()!.Equals("al", StringComparison.OrdinalIgnoreCase));
        if (configuration.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("launch.json contains no AL configuration.");

        var environmentType = Property(configuration, "environmentType");
        var server = Property(configuration, "server");
        if (string.IsNullOrWhiteSpace(environmentType))
            environmentType = string.IsNullOrWhiteSpace(server) ? null : "OnPrem";
        if (string.IsNullOrWhiteSpace(environmentType))
            throw new InvalidOperationException("The AL launch configuration must explicitly target Sandbox or OnPrem testing.");
        if (environmentType.Equals("Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AL tests cannot run against a production Business Central environment.");
        if (!environmentType.Equals("Sandbox", StringComparison.OrdinalIgnoreCase)
            && !environmentType.Equals("OnPrem", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported AL test environment type '{environmentType}'. Use Sandbox or OnPrem.");

        return new AlTestTarget(
            environmentType,
            Property(configuration, "environmentName"),
            server,
            Property(configuration, "serverInstance"),
            Property(configuration, "authentication"),
            Property(configuration, "tenant"),
            Property(configuration, "startupCompany"),
            Property(configuration, "name") ?? Path.GetFileName(project));
    }

    private static void AddTargetArguments(ProcessStartInfo startInfo, AlTestTarget target, string? companyOverride)
    {
        Add("--environmenttype", target.EnvironmentType);
        Add("--environmentname", target.EnvironmentName);
        Add("--server", target.Server);
        Add("--serverinstance", target.ServerInstance);
        Add("--authentication", target.Authentication);
        Add("--tenant", target.Tenant);
        Add("--company", companyOverride ?? target.Company);
        return;

        void Add(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains("${", StringComparison.Ordinal)) return;
            startInfo.ArgumentList.Add(name);
            startInfo.ArgumentList.Add(value);
        }
    }

    private static ProcessStartInfo BuildStartInfo(string alTool, string project, string command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = alTool.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : alTool,
            WorkingDirectory = project,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (alTool.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) startInfo.ArgumentList.Add(alTool);
        startInfo.ArgumentList.Add(command);
        return startInfo;
    }

    private static async Task<AlTestProcessResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        int timeoutMs,
        CancellationToken ct)
    {
        using var process = new Process { StartInfo = startInfo };
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new AlTestProcessResult(
                process.ExitCode,
                await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false),
                false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            ct.ThrowIfCancellationRequested();
            return new AlTestProcessResult(null, string.Empty, $"AL test command timed out after {timeoutMs}ms.", true);
        }
    }

    private static JsonElement? TryParseJson(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> Strings(JsonElement element, string property, int max)
    {
        if (!element.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var result = values.EnumerateArray().Take(max + 1)
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();
        if (result.Count > max) throw new ArgumentException($"At most {max} {property} entries are allowed.");
        return result;
    }

    private static string? Property(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string SelectionCommand(AlTestSelection selection, string project)
        => selection.Groups.Count > 0
            ? $"altool runtests --testgroups <{selection.Groups.Count} groups> --project {Quote(project)}"
            : $"altool runtests {selection.CodeunitId}{(selection.TestMethods.Count > 0 ? " --testmethods " + Quote(string.Join(',', selection.TestMethods)) : string.Empty)} --project {Quote(project)}";

    private static string Quote(string value)
        => value.Any(char.IsWhiteSpace) ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : value;

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + Environment.NewLine + "... output truncated ...";

    private sealed record AlTestSelection(int? CodeunitId, IReadOnlyList<string> TestMethods, IReadOnlyList<AlTestGroup> Groups);
    private sealed record AlTestGroup(int CodeunitId, IReadOnlyList<string> TestMethods);
    private sealed record AlTestTarget(
        string EnvironmentType,
        string? EnvironmentName,
        string? Server,
        string? ServerInstance,
        string? Authentication,
        string? Tenant,
        string? Company,
        string Name)
    {
        public string DisplayName => $"{Name} ({EnvironmentType})";
    }
}

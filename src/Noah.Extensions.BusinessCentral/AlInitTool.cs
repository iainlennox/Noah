using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Creates the conventional files for a new, compilable AL extension project.</summary>
public sealed class AlInitTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "al_init",
        "Creates a minimal Business Central AL extension project in the working directory by default, preserving existing files.",
        AlToolSupport.Schema("Create a Business Central AL extension project.",
            """
            {"project":{"type":"string","description":"Target directory. Defaults to the working directory."},
             "name":{"type":"string","description":"Extension name. Defaults to the target directory name."},
             "publisher":{"type":"string","description":"Publisher name. Defaults to Your Publisher."},
             "idFrom":{"type":"integer","description":"First object ID. Defaults to 50100."},
             "idTo":{"type":"integer","description":"Last object ID. Defaults to idFrom + 49."},
             "application":{"type":"string","description":"Optional Business Central application version. Omitted for a dependency-free empty extension."},
             "platform":{"type":"string","description":"Optional Business Central platform version. Omitted for a dependency-free empty extension."},
             "runtime":{"type":"string","description":"AL runtime version. Defaults to 15.0."},
             "environmentType":{"type":"string","description":"VS Code launch environment type, such as Sandbox or OnPrem."},
             "environmentName":{"type":"string","description":"Business Central environment name."},
             "tenant":{"type":"string","description":"Optional Business Central tenant."},
             "company":{"type":"string","description":"Optional company to open when launching."},
             "server":{"type":"string","description":"Optional on-premises server URL."},
             "serverInstance":{"type":"string","description":"Optional on-premises server instance."},
             "authentication":{"type":"string","description":"Optional launch authentication mode."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = BusinessCentralRepositoryScope.ResolveWithinBoundary(
                context.WorkingDirectory,
                AlToolSupport.String(arguments, "project") ?? context.WorkingDirectory);
            Directory.CreateDirectory(project);
            if (File.Exists(Path.Combine(project, "app.json")))
                return ToolResult.Fail($"The target directory already contains an AL project: {project}. No files were changed.");
            var hadExistingUserContent = HasExistingUserContent(project);

            var name = AlToolSupport.String(arguments, "name");
            if (string.IsNullOrWhiteSpace(name)) name = new DirectoryInfo(project).Name;
            if (string.IsNullOrWhiteSpace(name)) name = "Business Central Extension";
            var publisher = AlToolSupport.String(arguments, "publisher") ?? "Your Publisher";
            var idFrom = AlToolSupport.Int(arguments, "idFrom", 50_100);
            var idTo = AlToolSupport.Int(arguments, "idTo", idFrom + 49);
            if (idFrom < 1 || idTo < idFrom)
                return ToolResult.Fail("idFrom must be positive and idTo must be greater than or equal to idFrom.");

            var application = AlToolSupport.String(arguments, "application");
            var platform = AlToolSupport.String(arguments, "platform");
            if (!string.IsNullOrWhiteSpace(application) && string.IsNullOrWhiteSpace(platform))
                platform = application;
            var runtime = AlToolSupport.String(arguments, "runtime") ?? "15.0";
            var environmentType = AlToolSupport.String(arguments, "environmentType") ?? "Sandbox";
            var environmentName = AlToolSupport.String(arguments, "environmentName") ?? "sandbox";
            var created = new List<string>();
            var preserved = new List<string>();

            var manifest = new Dictionary<string, object?>
            {
                ["id"] = Guid.NewGuid(),
                ["name"] = name,
                ["publisher"] = publisher,
                ["version"] = "1.0.0.0",
                ["brief"] = $"{name} extension for Microsoft Dynamics 365 Business Central",
                ["description"] = $"{name} extension for Microsoft Dynamics 365 Business Central",
                ["privacyStatement"] = "",
                ["EULA"] = "",
                ["help"] = "",
                ["url"] = "",
                ["logo"] = "",
                ["dependencies"] = Array.Empty<object>(),
                ["screenshots"] = Array.Empty<string>(),
                ["idRanges"] = new[] { new { from = idFrom, to = idTo } },
                ["runtime"] = runtime,
                ["features"] = new[] { "NoImplicitWith" },
            };
            if (!string.IsNullOrWhiteSpace(platform)) manifest["platform"] = platform;
            if (!string.IsNullOrWhiteSpace(application)) manifest["application"] = application;
            await WriteNewAsync(Path.Combine(project, "app.json"), NoahJson.Serialize(manifest) + Environment.NewLine,
                created, preserved, project, ct).ConfigureAwait(false);

            await WriteNewAsync(Path.Combine(project, ".vscode", "settings.json"),
                """
                {
                  "al.packageCachePath": [".alpackages"]
                }
                """ + Environment.NewLine, created, preserved, project, ct).ConfigureAwait(false);

            var launch = new Dictionary<string, object?>
            {
                ["type"] = "al",
                ["request"] = "launch",
                ["name"] = $"{environmentName} ({environmentType})",
                ["environmentType"] = environmentType,
                ["environmentName"] = environmentName,
                ["startupObjectId"] = 22,
                ["startupObjectType"] = "Page",
                ["breakOnError"] = "All",
                ["launchBrowser"] = true,
            };
            AddLaunchValue("tenant");
            var company = AlToolSupport.String(arguments, "company");
            if (!string.IsNullOrWhiteSpace(company)) launch["startupCompany"] = company;
            AddLaunchValue("server");
            AddLaunchValue("serverInstance");
            AddLaunchValue("authentication");
            var launchDocument = new Dictionary<string, object?>
            {
                ["version"] = "0.2.0",
                ["configurations"] = new[] { launch },
            };
            await WriteNewAsync(Path.Combine(project, ".vscode", "launch.json"),
                NoahJson.Serialize(launchDocument) + Environment.NewLine,
                created, preserved, project, ct).ConfigureAwait(false);

            void AddLaunchValue(string property)
            {
                var value = AlToolSupport.String(arguments, property);
                if (!string.IsNullOrWhiteSpace(value)) launch[property] = value;
            }

            await WriteNewAsync(Path.Combine(project, ".gitignore"),
                """
                .alcache/
                .alpackages/
                .snapshots/
                .noah/activity.log
                .noah/debug.jsonl
                .noah/business-central-workflow.json
                .noah/evidence/
                .noah/session.json
                .noah/sessions/
                .irl/activity.log
                .irl/business-central-workflow.json
                .irl/evidence/
                .irl/session.json
                .irl/sessions/
                *.log
                bin/
                obj/
                *.app
                """ + Environment.NewLine, created, preserved, project, ct).ConfigureAwait(false);

            await WriteNewAsync(Path.Combine(project, "README.md"),
                $$"""
                # {{name}}

                {{name}} is a Microsoft Dynamics 365 Business Central extension published by {{publisher}}.

                ## Requirements

                - Visual Studio Code with the AL Language extension, or a compatible `alc` compiler
                - Business Central symbols in `.alpackages` when the extension uses platform APIs

                ## Build

                In Visual Studio Code, run the **AL: Package** command. To build directly with the compiler:

                ```text
                alc /project:. /packagecachepath:.alpackages /out:bin/{{name}}.app
                ```

                The initial project contains no AL objects and can be packaged without symbols. Add the
                appropriate `application` and `platform` versions to `app.json`, then download symbols,
                before adding objects that depend on Business Central APIs.

                ## Object ID range

                `{{idFrom}}-{{idTo}}`

                ## Project structure

                - `src/` — AL source grouped by object type
                - `Docs/` — design and user documentation
                - `.alpackages/` — downloaded symbol packages (not committed)
                - `.vscode/` — AL build and launch configuration

                ## Changes

                See [CHANGELOG.md](CHANGELOG.md).
                """ + Environment.NewLine, created, preserved, project, ct).ConfigureAwait(false);

            await WriteNewAsync(Path.Combine(project, "CHANGELOG.md"),
                """
                # Changelog

                All notable changes to this extension will be documented in this file.

                The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
                and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

                ## [Unreleased]

                ### Added

                - Initial empty Business Central extension structure.
                """ + Environment.NewLine, created, preserved, project, ct).ConfigureAwait(false);

            var directories = new[]
            {
                ".alpackages",
                "Docs",
                "src/codeunits",
                "src/controladdins",
                "src/entitlements",
                "src/enums",
                "src/enumextensions",
                "src/interfaces",
                "src/pagecustomizations",
                "src/pages",
                "src/pageextensions",
                "src/permissionsets",
                "src/permissionsetextensions",
                "src/profiles",
                "src/queries",
                "src/reports",
                "src/reportextensions",
                "src/tables",
                "src/tableextensions",
                "src/xmlports",
            };
            foreach (var directory in directories)
            {
                Directory.CreateDirectory(Path.Combine(project, directory));
                created.Add(directory + "/");
            }

            var workflowPath = Path.Combine(project, AlWorkflowTool.StatePath);
            var workflow = await AlWorkflowTool.ReadStateAsync(workflowPath, ct).ConfigureAwait(false);
            var workBranch = workflow?.Branch ?? AlWorkflowTool.WorkBranchName(
                workflow?.Title ?? name,
                workflow?.WorkflowId ?? Guid.NewGuid().ToString("N"));
            var git = await InitializeGitAsync(
                project, initializeWhenUnversioned: !hadExistingUserContent, workBranch, ct).ConfigureAwait(false);
            if (workflow is not null)
                await AlWorkflowTool.WriteStateAsync(
                    workflow with
                    {
                        Repository = git.Repository ?? workflow.Repository,
                        BaseBranch = git.BaselineCommitCreated ? "main" : workflow.BaseBranch,
                        BaseRevision = git.Commit ?? workflow.BaseRevision,
                        Branch = git.Branch ?? workflow.Branch,
                        DocumentationBaselineCaptured = true,
                        ReadmeBaselineHash = AlWorkflowTool.DocumentationHash(project, "README.md"),
                        ChangelogBaselineHash = AlWorkflowTool.DocumentationHash(project, "CHANGELOG.md"),
                    },
                    workflowPath,
                    ct).ConfigureAwait(false);

            return ToolResult.Ok(new
            {
                project,
                created = true,
                files = created,
                directories,
                preserved,
                objectIdRange = new { from = idFrom, to = idTo },
                git,
                nextStep = application is null && platform is null
                    ? "Run al_build. Add target application/platform versions and download symbols before using Business Central APIs."
                    : "Download compatible symbols into .alpackages, then run al_build.",
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return ToolResult.Fail($"Could not create the AL project: {ex.Message}");
        }
    }

    public static bool HasExistingUserContent(string project, string? logFilePath = null)
    {
        if (!Directory.Exists(project)) return false;

        string? fullLogPath = string.IsNullOrWhiteSpace(logFilePath) ? null : Path.GetFullPath(logFilePath);

        foreach (var entry in Directory.EnumerateFileSystemEntries(project, "*", SearchOption.AllDirectories))
        {
            if (fullLogPath is not null && string.Equals(Path.GetFullPath(entry), fullLogPath, StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(project, entry).Replace('\\', '/');
            if (relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal)) continue;
            if (relative == ".noah" || relative.StartsWith(".noah/", StringComparison.Ordinal)) continue;
            if (relative == ".irl" || relative.StartsWith(".irl/", StringComparison.Ordinal)) continue;
            if (relative == ".vscode" || relative.StartsWith(".vscode/", StringComparison.Ordinal)) continue;
            if (relative == "skills" || relative.StartsWith("skills/", StringComparison.Ordinal)) continue;
            if (relative is ".gitignore" or ".gitattributes") continue;
            if (relative is ".DS_Store" or "Thumbs.db" or "desktop.ini") continue;
            if (relative.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
            if (relative is "Docs" or "Docs/extension-spec.md" or "Docs/implementation-plan.md") continue;

            if (Directory.Exists(entry)) continue;

            return true;
        }

        return false;
    }

    private static async Task<GitInitialization> InitializeGitAsync(
        string project,
        bool initializeWhenUnversioned,
        string workBranch,
        CancellationToken ct)
    {
        var enclosingRepository = FindEnclosingRepository(new DirectoryInfo(project));
        if (enclosingRepository is not null)
        {
            return new GitInitialization(
                Repository: enclosingRepository,
                Initialized: false,
                BaselineCommitCreated: false,
                Commit: null,
                Branch: null,
                Warning: "The project is already inside an existing Git repository; no nested repository or automatic commit was created.");
        }

        if (!initializeWhenUnversioned)
        {
            return new GitInitialization(
                Repository: null,
                Initialized: false,
                BaselineCommitCreated: false,
                Commit: null,
                Branch: null,
                Warning: "Existing workspace content was preserved; Git was not initialized and no automatic commit was created.");
        }

        var initialized = await RunGitAsync(project, ["init", "-b", "main"], ct).ConfigureAwait(false);
        if (!initialized.Ok)
        {
            initialized = await RunGitAsync(project, ["init"], ct).ConfigureAwait(false);
            if (!initialized.Ok)
            {
                return new GitInitialization(
                    Repository: null,
                    Initialized: false,
                    BaselineCommitCreated: false,
                    Commit: null,
                    Branch: null,
                    Warning: $"The extension was created, but Git could not be initialized: {initialized.Error}");
            }

            var mainBranch = await RunGitAsync(project, ["symbolic-ref", "HEAD", "refs/heads/main"], ct).ConfigureAwait(false);
            if (!mainBranch.Ok)
            {
                return new GitInitialization(
                    Repository: project,
                    Initialized: true,
                    BaselineCommitCreated: false,
                    Commit: null,
                    Branch: null,
                    Warning: $"Git was initialized, but the default branch could not be named main: {mainBranch.Error}");
            }
        }

        var staged = await RunGitAsync(project, ["add", "--all"], ct).ConfigureAwait(false);
        if (!staged.Ok)
        {
            return new GitInitialization(
                Repository: project,
                Initialized: true,
                BaselineCommitCreated: false,
                Commit: null,
                Branch: null,
                Warning: $"Git was initialized, but the scaffold could not be staged: {staged.Error}");
        }

        var name = await RunGitAsync(project, ["config", "--get", "user.name"], ct).ConfigureAwait(false);
        var email = await RunGitAsync(project, ["config", "--get", "user.email"], ct).ConfigureAwait(false);
        var commitArguments = new List<string>();
        if (!name.Ok || string.IsNullOrWhiteSpace(name.Output))
            commitArguments.AddRange(["-c", "user.name=Noah"]);
        if (!email.Ok || string.IsNullOrWhiteSpace(email.Output))
            commitArguments.AddRange(["-c", "user.email=noah@localhost"]);
        commitArguments.AddRange(["commit", "-m", "Initial Business Central extension scaffold"]);

        var committed = await RunGitAsync(project, commitArguments, ct).ConfigureAwait(false);
        if (!committed.Ok)
        {
            return new GitInitialization(
                Repository: project,
                Initialized: true,
                BaselineCommitCreated: false,
                Commit: null,
                Branch: null,
                Warning: $"Git was initialized and the scaffold was staged, but the baseline commit failed: {committed.Error}");
        }

        var revision = await RunGitAsync(project, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
        var branched = await RunGitAsync(project, ["switch", "-c", workBranch], ct).ConfigureAwait(false);
        return new GitInitialization(
            Repository: project,
            Initialized: true,
            BaselineCommitCreated: true,
            Commit: revision.Ok ? revision.Output.Trim() : null,
            Branch: branched.Ok ? workBranch : null,
            Warning: !revision.Ok
                ? $"The baseline commit was created, but its revision could not be read: {revision.Error}"
                : branched.Ok
                    ? null
                    : $"The baseline commit was created, but work branch '{workBranch}' could not be created: {branched.Error}");
    }

    private static string? FindEnclosingRepository(DirectoryInfo? directory)
    {
        for (var current = directory; current is not null; current = current.Parent)
        {
            var marker = Path.Combine(current.FullName, ".git");
            if (BusinessCentralRepositoryScope.IsGitMarker(marker)) return current.FullName;
        }
        return null;
    }

    private static async Task<GitResult> RunGitAsync(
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
            if (!process.Start()) return new GitResult(false, string.Empty, "Git did not start.");
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return process.ExitCode == 0
                ? new GitResult(true, output.Trim(), string.Empty)
                : new GitResult(false, output.Trim(), FirstNonEmpty(error, output, $"git exited with code {process.ExitCode}."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new GitResult(false, string.Empty, ex.Message);
        }
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "Unknown Git error.";

    private sealed record GitInitialization(
        string? Repository,
        bool Initialized,
        bool BaselineCommitCreated,
        string? Commit,
        string? Branch,
        string? Warning);

    private sealed record GitResult(bool Ok, string Output, string Error);

    private static async Task WriteNewAsync(
        string path,
        string content,
        List<string> created,
        List<string> preserved,
        string project,
        CancellationToken ct)
    {
        if (File.Exists(path))
        {
            preserved.Add(Path.GetRelativePath(project, path));
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
        created.Add(Path.GetRelativePath(project, path));
    }

}

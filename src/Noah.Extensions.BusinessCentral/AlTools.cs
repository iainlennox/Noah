using System.Diagnostics;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Defines the local source boundary used by Business Central tooling.</summary>
public static class BusinessCentralRepositoryScope
{
    public static string FindBoundary(string workingDirectory)
    {
        var origin = Path.GetFullPath(workingDirectory);
        for (var current = new DirectoryInfo(origin); current is not null; current = current.Parent)
        {
            var marker = Path.Combine(current.FullName, ".git");
            if (IsGitMarker(marker)) return current.FullName;
        }

        return origin;
    }

    internal static bool IsGitMarker(string marker)
    {
        if (Directory.Exists(marker))
            return File.Exists(Path.Combine(marker, "HEAD"));
        if (!File.Exists(marker)) return false;

        try
        {
            return File.ReadLines(marker).FirstOrDefault()?.TrimStart()
                .StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string ResolveWithinBoundary(string workingDirectory, string requested)
    {
        var boundary = FindBoundary(workingDirectory);
        var candidate = Path.GetFullPath(requested, workingDirectory);
        if (!Contains(boundary, candidate))
            throw new InvalidOperationException(
                $"Path '{candidate}' is outside the current Business Central repository boundary '{boundary}'. " +
                "Neighboring repositories cannot be used as source or evidence.");
        return candidate;
    }

    public static bool Contains(string boundary, string candidate)
    {
        var root = Path.GetFullPath(boundary).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class AlToolSupport
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".alpackages", ".snapshots", "bin", "obj", "node_modules"
    };

    public static JsonDocument Schema(string description, string properties, params string[] required)
    {
        var requiredClause = required.Length == 0
            ? string.Empty
            : $",\"required\":{JsonSerializer.Serialize(required)}";
        return JsonDocument.Parse(
            $"{{\"type\":\"object\",\"description\":{JsonSerializer.Serialize(description)}," +
            $"\"properties\":{properties}{requiredClause},\"additionalProperties\":false}}");
    }

    public static string? String(JsonElement arguments, string name)
        => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static int Int(JsonElement arguments, string name, int fallback)
        => arguments.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : fallback;

    public static string ResolveProject(string workingDirectory, string? requested)
    {
        var candidate = BusinessCentralRepositoryScope.ResolveWithinBoundary(
            workingDirectory, requested ?? workingDirectory);
        if (File.Exists(candidate) && Path.GetFileName(candidate).Equals("app.json", StringComparison.OrdinalIgnoreCase))
            return Path.GetDirectoryName(candidate)!;
        if (File.Exists(Path.Combine(candidate, "app.json"))) return candidate;

        var manifests = EnumerateFiles(candidate, "app.json", 50).ToList();
        return manifests.Count switch
        {
            0 => throw new DirectoryNotFoundException($"No app.json was found under {candidate}."),
            1 => Path.GetDirectoryName(manifests[0])!,
            _ => throw new InvalidOperationException(
                $"Multiple AL projects were found. Pass 'project': {string.Join(", ", manifests.Select(Path.GetDirectoryName))}"),
        };
    }

    public static IEnumerable<string> EnumerateFiles(string root, string pattern, int limit)
    {
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>();
        pending.Push(root);
        var emitted = 0;
        while (pending.Count > 0 && emitted < limit)
        {
            var directory = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> directories;
            try
            {
                files = Directory.EnumerateFiles(directory, pattern).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                directories = Directory.EnumerateDirectories(directory).OrderByDescending(x => x, StringComparer.Ordinal).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
                if (++emitted >= limit) yield break;
            }

            foreach (var child in directories)
                if (!IgnoredDirectories.Contains(Path.GetFileName(child))) pending.Push(child);
        }
    }
}

public sealed class AlProjectTool : ITool
{
    public ToolSchema Schema { get; } = new(
        "al_project",
        "Inspects a Business Central AL project manifest, workspace layout and local symbol packages.",
        AlToolSupport.Schema("Inspect an AL project.",
            """
            {"project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var manifestPath = Path.Combine(project, "app.json");
            await using var stream = File.OpenRead(manifestPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var manifest = document.RootElement.Clone();
            var sources = AlToolSupport.EnumerateFiles(project, "*.al", 10_001).ToList();
            var packages = Directory.Exists(Path.Combine(project, ".alpackages"))
                ? Directory.EnumerateFiles(Path.Combine(project, ".alpackages"), "*.app").OrderBy(x => x).ToList()
                : new List<string>();

            return ToolResult.Ok(new
            {
                project,
                manifestPath,
                manifest,
                alSourceFiles = Math.Min(sources.Count, 10_000),
                sourceCountTruncated = sources.Count > 10_000,
                symbolPackages = packages.Select(Path.GetFileName).ToList(),
                hasLaunchConfiguration = File.Exists(Path.Combine(project, ".vscode", "launch.json")),
                hasRuleset = Directory.EnumerateFiles(project, "*.ruleset.json", SearchOption.TopDirectoryOnly).Any(),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return ToolResult.Fail(ex.Message);
        }
    }
}

public sealed partial class AlObjectsTool : ITool
{
    private static readonly Regex Declaration = ObjectDeclarationRegex();

    public ToolSchema Schema { get; } = new(
        "al_objects",
        "Lists AL object kinds, IDs, names, extension targets and source locations.",
        AlToolSupport.Schema("Inventory the objects in an AL project.",
            """
            {"project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "kind":{"type":"string","description":"Optional object kind filter, such as tableextension or codeunit."},
             "maxResults":{"type":"integer","description":"Maximum objects returned. Defaults to 1000."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var kindFilter = AlToolSupport.String(arguments, "kind");
            var max = Math.Clamp(AlToolSupport.Int(arguments, "maxResults", 1000), 1, 5000);
            var objects = new List<object>();
            var total = 0;

            foreach (var path in AlToolSupport.EnumerateFiles(project, "*.al", 20_000))
            {
                ct.ThrowIfCancellationRequested();
                var source = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                foreach (Match match in Declaration.Matches(source))
                {
                    var kind = match.Groups["kind"].Value.ToLowerInvariant();
                    if (!string.IsNullOrWhiteSpace(kindFilter) && !kind.Equals(kindFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    total++;
                    if (objects.Count >= max) continue;
                    var line = source.AsSpan(0, match.Index).Count('\n') + 1;
                    objects.Add(new
                    {
                        kind,
                        id = int.TryParse(match.Groups["id"].Value, out var id) ? id : (int?)null,
                        name = Unquote(match.Groups["name"].Value.Trim()),
                        extends = match.Groups["extends"].Success ? Unquote(match.Groups["extends"].Value.Trim()) : null,
                        file = Path.GetRelativePath(project, path),
                        line,
                    });
                }
            }

            return ToolResult.Ok(new { project, count = total, truncated = total > objects.Count, objects });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ToolResult.Fail(ex.Message);
        }
    }

    private static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].Replace("\"\"", "\"")
            : value;

    [GeneratedRegex(
        """(?im)^\s*(?<kind>tableextension|pageextension|reportextension|enumextension|permissionsetextension|table|page|report|codeunit|query|xmlport|enum|interface|permissionset|profile|controladdin|entitlement)\s+(?:(?<id>\d+)\s+)?(?<name>"(?:""|[^"])+"|[A-Za-z_][\w.]*)\s*(?:extends\s+(?<extends>"(?:""|[^"])+"|[^\s{]+))?\s*\{""",
        RegexOptions.CultureInvariant)]
    private static partial Regex ObjectDeclarationRegex();
}

public sealed class AlBuildTool : ITool
{
    private readonly VerificationEvidenceStore _evidence;

    public AlBuildTool() : this(new VerificationEvidenceStore())
    {
    }

    internal AlBuildTool(VerificationEvidenceStore evidence)
    {
        _evidence = evidence;
    }

    public ToolSchema Schema { get; } = new(
        "al_build",
        "Compiles a Business Central AL project with the AL compiler and returns its diagnostics.",
        AlToolSupport.Schema("Compile an AL project.",
            """
            {"project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "compilerPath":{"type":"string","description":"Path to alc/alc.exe/alc.dll. Falls back to AL_COMPILER_PATH, an installed AL VS Code extension, or PATH."},
             "packageCachePath":{"type":"string","description":"Symbol package directory. Defaults to <project>/.alpackages."},
             "outputPath":{"type":"string","description":"Output .app path. Defaults to <project>/bin/<manifest-name>.app."},
             "rulesetPath":{"type":"string","description":"Optional ruleset JSON path."},
             "timeoutMs":{"type":"integer","description":"Timeout in milliseconds. Defaults to 120000."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var compiler = AlCompilerLocator.Resolve(AlToolSupport.String(arguments, "compilerPath"));
            var packageCache = Path.GetFullPath(
                AlToolSupport.String(arguments, "packageCachePath") ?? Path.Combine(project, ".alpackages"), project);
            var output = Path.GetFullPath(
                AlToolSupport.String(arguments, "outputPath") ?? Path.Combine(project, "bin", GetPackageName(project)), project);
            var ruleset = AlToolSupport.String(arguments, "rulesetPath");
            var timeoutMs = Math.Clamp(AlToolSupport.Int(arguments, "timeoutMs", 120_000), 1_000, 1_800_000);

            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var start = new ProcessStartInfo
            {
                FileName = compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : compiler,
                WorkingDirectory = project,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(Path.GetFullPath(compiler, project));
            start.ArgumentList.Add($"/project:{project}");
            start.ArgumentList.Add($"/packagecachepath:{packageCache}");
            start.ArgumentList.Add($"/out:{output}");
            if (!string.IsNullOrWhiteSpace(ruleset)) start.ArgumentList.Add($"/ruleset:{Path.GetFullPath(ruleset, project)}");

            using var process = new Process { StartInfo = start };
            process.Start();
            string stdout;
            string stderr;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(timeoutMs);
                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                    stderr = (await stderrTask.ConfigureAwait(false)).Trim();
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    await RecordBuildAsync(project, compiler, output, null, false, string.Empty,
                        ct.IsCancellationRequested ? "Cancelled." : $"AL compilation timed out after {timeoutMs}ms.", CancellationToken.None).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return ToolResult.Fail($"AL compilation timed out after {timeoutMs}ms.");
                }
            }

            if (process.ExitCode != 0)
            {
                await RecordBuildAsync(project, compiler, output, process.ExitCode, false, stdout, stderr, ct).ConfigureAwait(false);
                return ToolResult.Fail($"AL compiler exited with code {process.ExitCode}.\n{stdout}\n{stderr}".Trim());
            }

            var receipt = await RecordBuildAsync(project, compiler, output, process.ExitCode, true, stdout, stderr, ct).ConfigureAwait(false);
            return ToolResult.Ok(new
            {
                project,
                compiler,
                output,
                exitCode = process.ExitCode,
                stdout,
                stderr,
                artifactHash = receipt.ArtifactHash,
                verificationReceipt = Path.Combine(project, VerificationEvidenceStore.EvidenceDirectory, VerificationEvidenceStore.BuildReceiptName),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException)
        {
            return ToolResult.Fail($"Could not run the AL compiler: {ex.Message} Install the AL Language extension, or set compilerPath or AL_COMPILER_PATH to alc, alc.exe or alc.dll.");
        }
    }

    private static string GetPackageName(string project)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "app.json")));
        var name = document.RootElement.TryGetProperty("name", out var value) ? value.GetString() : null;
        var safe = string.Concat((name ?? "extension").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return $"{safe}.app";
    }

    private async Task<BuildReceipt> RecordBuildAsync(
        string project,
        string compiler,
        string output,
        int? exitCode,
        bool succeeded,
        string stdout,
        string stderr,
        CancellationToken ct)
    {
        var receipt = new BuildReceipt(
            DateTimeOffset.UtcNow,
            project,
            compiler,
            output,
            exitCode,
            succeeded,
            stdout,
            stderr,
            succeeded && File.Exists(output) ? VerificationEvidenceStore.HashFile(output) : null,
            VerificationEvidenceStore.HashProjectInputs(project));
        await _evidence.RecordBuildAsync(project, receipt, ct).ConfigureAwait(false);
        return receipt;
    }
}

internal static class AlCompilerLocator
{
    private const string ExtensionPrefix = "ms-dynamics-smb.al-";

    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var fromEnvironment = Environment.GetEnvironmentVariable("AL_COMPILER_PATH");
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var installed = FindInstalledCompiler(
        [
            Path.Combine(profile, ".vscode", "extensions"),
            Path.Combine(profile, ".vscode-oss", "extensions"),
            Path.Combine(profile, ".vscode-server", "extensions"),
        ]);
        return installed ?? (OperatingSystem.IsWindows() ? "alc.exe" : "alc");
    }

    internal static string? FindInstalledCompiler(IEnumerable<string> extensionRoots)
    {
        var installations = new List<(Version Version, string Path)>();
        foreach (var root in extensionRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root, $"{ExtensionPrefix}*"))
                    installations.Add((ExtensionVersion(directory), directory));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore an inaccessible editor extension root and try the remaining roots.
            }
        }

        foreach (var installation in installations
                     .OrderByDescending(item => item.Version)
                     .ThenByDescending(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            var candidates = new[]
            {
                Path.Combine(installation.Path, "bin", "alc.dll"),
                Path.Combine(installation.Path, "bin", "alc.exe"),
                Path.Combine(installation.Path, "bin", "alc"),
                Path.Combine(installation.Path, "bin", "win32", "alc.exe"),
                Path.Combine(installation.Path, "bin", "linux", "alc"),
            };
            var compiler = candidates.FirstOrDefault(File.Exists);
            if (compiler is not null) return compiler;
        }

        return null;
    }

    private static Version ExtensionVersion(string directory)
    {
        var name = Path.GetFileName(directory);
        return name.StartsWith(ExtensionPrefix, StringComparison.OrdinalIgnoreCase)
               && Version.TryParse(name[ExtensionPrefix.Length..], out var version)
            ? version
            : new Version();
    }
}

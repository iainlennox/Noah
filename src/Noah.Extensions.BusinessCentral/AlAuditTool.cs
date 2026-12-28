using System.Text;
using System.Text.Json;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Creates a verification report from host-recorded documentation and compiler evidence.</summary>
public sealed class AlAuditTool : ITool
{
    private const string ReportPath = "Docs/verification-report.md";
    private readonly VerificationEvidenceStore _evidence;
    private readonly BusinessCentralAuthoringOptions _authoring;

    public AlAuditTool() : this(new VerificationEvidenceStore(), new BusinessCentralAuthoringOptions())
    {
    }

    internal AlAuditTool(
        VerificationEvidenceStore evidence,
        BusinessCentralAuthoringOptions? authoring = null)
    {
        _evidence = evidence;
        _authoring = authoring ?? new BusinessCentralAuthoringOptions();
    }

    public ToolSchema Schema { get; } = new(
        "al_audit",
        "Writes a proportional Business Central AL verification report from applicable documentation, compiler and validation evidence.",
        AlToolSupport.Schema("Create an evidence-backed AL verification report without requiring irrelevant documentation claims.",
            """
            {"project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "summary":{"type":"string","description":"Concise description of the code change being verified."},
             "claims":{"type":"array","maxItems":30,"items":{"type":"object","properties":{
               "claim":{"type":"string","description":"A specific statement about the AL API or construct used."},
               "evidence":{"type":"array","minItems":1,"maxItems":10,"items":{"type":"object","properties":{
                 "evidenceId":{"type":"string","description":"An ID returned by microsoft_docs_fetch."},
                 "quotation":{"type":"string","minLength":1,"maxLength":2000,"description":"An exact, claim-specific quotation copied verbatim from that fetched document."}
               },"required":["evidenceId","quotation"],"additionalProperties":false},"description":"Fetched sources and exact supporting quotations."},
               "files":{"type":"array","maxItems":20,"items":{"type":"string"},"description":"Project-relative source files to which this claim applies."}
             },"required":["claim","evidence"],"additionalProperties":false}},
             "documentationNotApplicableReason":{"type":"string","description":"Required when claims are omitted. Explain why the change makes no platform-dependent documentation claim."},
             "tests":{"type":"array","maxItems":20,"items":{"type":"string"},"description":"Optional unverified notes retained for compatibility. Use source-bound al_validate or al_test receipts for verified behavioral evidence."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var summary = AlToolSupport.String(arguments, "summary") ?? "Business Central AL changes";
            var claims = ParseClaims(arguments);
            var documentationNotApplicableReason = AlToolSupport.String(arguments, "documentationNotApplicableReason");
            if (claims.Count == 0 && string.IsNullOrWhiteSpace(documentationNotApplicableReason))
                return ToolResult.Fail(
                    "Provide at least one documentation claim, or explain why documentation evidence is not applicable with 'documentationNotApplicableReason'.");
            if (claims.Count > 0 && !string.IsNullOrWhiteSpace(documentationNotApplicableReason))
                return ToolResult.Fail(
                    "Do not provide 'documentationNotApplicableReason' when documentation claims are present.");

            var evidence = _evidence.DocumentationSnapshot();

            var resolved = new List<ResolvedClaim>();
            foreach (var claim in claims)
            {
                var citations = new List<ResolvedCitation>();
                foreach (var citation in claim.Evidence.DistinctBy(x => (x.EvidenceId, x.Quotation)))
                {
                    if (!evidence.TryGetValue(citation.EvidenceId, out var record))
                        return ToolResult.Fail($"Evidence '{citation.EvidenceId}' was not created by a Microsoft documentation tool in this workspace.");
                    if (!record.Kind.Equals("fetch", StringComparison.Ordinal) || record.Url is null
                        || !MicrosoftLearnFetchTool.TryOfficialLearnUrl(record.Url, out _))
                        return ToolResult.Fail($"Evidence '{citation.EvidenceId}' is not a fetched official Microsoft Learn page and cannot be cited.");
                    if (!record.Content.Contains(citation.Quotation, StringComparison.Ordinal))
                        return ToolResult.Fail(
                            $"Quotation for claim '{claim.Claim}' was not found verbatim in fetched evidence '{citation.EvidenceId}'.");
                    citations.Add(new ResolvedCitation(record, citation.Quotation));
                }
                if (citations.Count == 0) return ToolResult.Fail($"Claim '{claim.Claim}' has no fetched documentation evidence.");
                resolved.Add(new ResolvedClaim(claim.Claim, ResolveFiles(project, claim.Files), citations));
            }

            var build = _evidence.GetBuildReceipt(project);
            var currentSourceHash = VerificationEvidenceStore.HashProjectInputs(project);
            var compilerVerified = build?.Succeeded == true
                && string.Equals(build.SourceHash, currentSourceHash, StringComparison.Ordinal);
            var validations = _evidence.GetValidationReceipts(project);
            var behavioralValidationVerified = validations.Any(receipt =>
                receipt.Succeeded && receipt.SourceBindingVerified
                && string.Equals(receipt.SourceHash, currentSourceHash, StringComparison.Ordinal));
            var manifest = await ReadManifestAsync(project, ct).ConfigureAwait(false);
            var tests = Strings(arguments, "tests");
            var reportFile = Path.Combine(project, ReportPath);
            if (!_authoring.IsComplete)
                return ToolResult.Fail(
                    "Business Central authoring identity is required to create the verification report. " +
                    "Configure companyName, developerName and developerEmail, then run al_audit again.");
            var createdOn = ExistingCreatedOn(reportFile) ?? CurrentDate();
            var report = Render(
                summary, project, manifest, resolved, build, currentSourceHash, compilerVerified, validations,
                behavioralValidationVerified, tests,
                documentationNotApplicableReason, _authoring, createdOn, CurrentDate());
            Directory.CreateDirectory(Path.GetDirectoryName(reportFile)!);
            await File.WriteAllTextAsync(reportFile, report, new UTF8Encoding(false), ct).ConfigureAwait(false);

            return ToolResult.Ok(new
            {
                project,
                report = reportFile,
                documentationClaims = resolved.Count,
                documentationApplicable = resolved.Count > 0,
                documentationNotApplicableReason,
                citedPages = resolved.SelectMany(x => x.Citations).Select(x => x.Evidence.Url).Distinct(StringComparer.Ordinal).Count(),
                compilerVerified,
                compilerEvidenceAvailable = build is not null,
                compilerEvidenceStale = build is not null && !string.Equals(build.SourceHash, currentSourceHash, StringComparison.Ordinal),
                validationReceipts = validations.Count,
                behavioralValidationVerified,
                behavioralTestsVerified = behavioralValidationVerified,
                note = "Documentation, compilation and validation receipts are reported independently. Unverified test notes never count as behavioral proof.",
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return ToolResult.Fail($"Could not create the AL verification audit: {ex.Message}");
        }
    }

    private static IReadOnlyList<AuditClaim> ParseClaims(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("claims", out var claims) || claims.ValueKind != JsonValueKind.Array)
            return Array.Empty<AuditClaim>();
        var result = new List<AuditClaim>();
        foreach (var item in claims.EnumerateArray().Take(31))
        {
            var claim = AlToolSupport.String(item, "claim");
            var evidence = ParseEvidence(item);
            if (string.IsNullOrWhiteSpace(claim)) throw new ArgumentException("Every audit claim requires non-empty 'claim' text.");
            result.Add(new AuditClaim(claim, evidence, Strings(item, "files")));
        }
        if (result.Count > 30) throw new ArgumentException("At most 30 audit claims are allowed.");
        return result;
    }

    private static IReadOnlyList<AuditCitation> ParseEvidence(JsonElement claim)
    {
        if (!claim.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Array)
            return Array.Empty<AuditCitation>();
        var result = new List<AuditCitation>();
        foreach (var item in evidence.EnumerateArray().Take(11))
        {
            var evidenceId = AlToolSupport.String(item, "evidenceId");
            var quotation = AlToolSupport.String(item, "quotation");
            if (string.IsNullOrWhiteSpace(evidenceId) || string.IsNullOrWhiteSpace(quotation))
                throw new ArgumentException("Every audit evidence entry requires non-empty 'evidenceId' and 'quotation' values.");
            if (quotation.Length > 2000) throw new ArgumentException("Audit quotations cannot exceed 2000 characters.");
            result.Add(new AuditCitation(evidenceId, quotation));
        }
        if (result.Count > 10) throw new ArgumentException("Each audit claim can cite at most 10 evidence passages.");
        return result;
    }

    private static IReadOnlyList<VerifiedFile> ResolveFiles(string project, IReadOnlyList<string> requested)
    {
        var root = Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var files = new List<VerifiedFile>();
        foreach (var relative in requested.Distinct(StringComparer.Ordinal))
        {
            var path = Path.GetFullPath(relative, project);
            if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path))
                throw new ArgumentException($"Audit source file '{relative}' must be an existing file inside the AL project.");
            files.Add(new VerifiedFile(Path.GetRelativePath(project, path), VerificationEvidenceStore.HashFile(path)));
        }
        return files;
    }

    private static async Task<ManifestFacts> ReadManifestAsync(string project, CancellationToken ct)
    {
        await using var stream = File.OpenRead(Path.Combine(project, "app.json"));
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = document.RootElement;
        return new ManifestFacts(
            root.TryGetProperty("name", out var name) ? name.GetString() : null,
            root.TryGetProperty("application", out var application) ? application.GetString() : null,
            root.TryGetProperty("platform", out var platform) ? platform.GetString() : null,
            root.TryGetProperty("runtime", out var runtime) ? runtime.GetString() : null);
    }

    private static string Render(
        string summary,
        string project,
        ManifestFacts manifest,
        IReadOnlyList<ResolvedClaim> claims,
        BuildReceipt? build,
        string currentSourceHash,
        bool compilerVerified,
        IReadOnlyList<ValidationReceipt> validations,
        bool behavioralValidationVerified,
        IReadOnlyList<string> tests,
        string? documentationNotApplicableReason,
        BusinessCentralAuthoringOptions authoring,
        string createdOn,
        string updatedOn)
    {
        var text = new StringBuilder()
            .AppendLine("<!--")
            .AppendLine($"  Author:       {authoring.DeveloperName} <{authoring.DeveloperEmail}>")
            .AppendLine($"  Created:      {createdOn}")
            .AppendLine($"  Last Updated: {updatedOn}")
            .AppendLine($"  Updated By:   {authoring.DeveloperName} <{authoring.DeveloperEmail}>")
            .AppendLine("-->")
            .AppendLine()
            .AppendLine("# AL verification report")
            .AppendLine()
            .AppendLine($"**Generated (UTC):** {DateTimeOffset.UtcNow:O}  ")
            .AppendLine($"**Project:** `{EscapeInline(Path.GetFileName(project))}`  ")
            .AppendLine($"**Summary:** {summary}")
            .AppendLine()
            .AppendLine("## Target")
            .AppendLine()
            .AppendLine($"- Name: `{EscapeInline(manifest.Name ?? "not specified")}`")
            .AppendLine($"- Application: `{EscapeInline(manifest.Application ?? "not specified")}`")
            .AppendLine($"- Platform: `{EscapeInline(manifest.Platform ?? "not specified")}`")
            .AppendLine($"- Runtime: `{EscapeInline(manifest.Runtime ?? "not specified")}`")
            .AppendLine()
            .AppendLine("## Documentation evidence")
            .AppendLine();

        if (claims.Count == 0)
        {
            text.AppendLine("Documentation evidence is **not applicable** to this change.")
                .AppendLine()
                .AppendLine($"Reason: {documentationNotApplicableReason}")
                .AppendLine();
        }

        foreach (var claim in claims)
        {
            text.AppendLine($"### {claim.Claim}").AppendLine();
            if (claim.Files.Count > 0)
            {
                text.AppendLine("Code:");
                foreach (var file in claim.Files) text.AppendLine($"- `{EscapeInline(file.Path)}` — `{file.Hash}`");
                text.AppendLine();
            }
            text.AppendLine("Sources:");
            foreach (var citation in claim.Citations)
            {
                var source = citation.Evidence;
                var title = source.Title ?? source.Url!;
                text.AppendLine($"- [{EscapeLinkText(title)}]({source.Url}) — `{source.Id}`, retrieved {source.RetrievedAtUtc:O}, `{source.ContentHash}`");
                text.AppendLine($"  > {FormatQuotation(citation.Quotation)}");
            }
            text.AppendLine();
        }

        text.AppendLine("## Compiler verification").AppendLine();
        if (build is null)
        {
            text.AppendLine("No host-recorded `al_build` result is available. Compilation is **not verified**.").AppendLine();
        }
        else
        {
            var status = !build.Succeeded
                ? "failed"
                : compilerVerified ? "passed" : "stale — project inputs changed after compilation";
            text.AppendLine($"- Status: **{status}**")
                .AppendLine($"- Completed: `{build.CompletedAtUtc:O}`")
                .AppendLine($"- Compiler: `{EscapeInline(build.Compiler)}`")
                .AppendLine($"- Exit code: `{build.ExitCode?.ToString() ?? "not available"}`")
                .AppendLine($"- Output: `{EscapeInline(Path.GetRelativePath(project, build.Output))}`")
                .AppendLine($"- Artifact: `{build.ArtifactHash ?? "not produced"}`")
                .AppendLine($"- Inputs at build: `{build.SourceHash}`")
                .AppendLine($"- Current inputs: `{currentSourceHash}`");
            if (!string.IsNullOrWhiteSpace(build.StandardOutput))
                text.AppendLine().AppendLine("```text").AppendLine(TruncateFence(build.StandardOutput)).AppendLine("```");
            if (!string.IsNullOrWhiteSpace(build.StandardError))
                text.AppendLine().AppendLine("```text").AppendLine(TruncateFence(build.StandardError)).AppendLine("```");
            text.AppendLine();
        }

        text.AppendLine("## Behavioural verification").AppendLine();
        if (validations.Count == 0)
            text.AppendLine("No host-recorded validation receipts are available.").AppendLine();
        foreach (var validation in validations)
        {
            var current = string.Equals(validation.SourceHash, currentSourceHash, StringComparison.Ordinal);
            var status = !current ? "stale — project inputs changed after validation"
                : !validation.Succeeded ? "failed"
                : validation.SourceBindingVerified ? "passed" : "passed, but deployment was not bound to current source";
            text.AppendLine($"### {validation.Description}").AppendLine()
                .AppendLine($"- Receipt: `{validation.Id}`")
                .AppendLine($"- Kind: `{validation.Kind}`")
                .AppendLine($"- Status: **{status}**")
                .AppendLine($"- Completed: `{validation.CompletedAtUtc:O}`")
                .AppendLine($"- Inputs validated: `{validation.SourceHash}`")
                .AppendLine($"- Current-source binding: **{(validation.SourceBindingVerified ? "verified" : "not verified")}**");
            if (!string.IsNullOrWhiteSpace(validation.Command))
                text.AppendLine($"- Command: `{EscapeInline(validation.Command)}`")
                    .AppendLine($"- Exit code: `{validation.ExitCode?.ToString() ?? "not available"}`");
            if (validation.Metadata is not null)
                foreach (var item in validation.Metadata.OrderBy(x => x.Key, StringComparer.Ordinal))
                    if (!string.IsNullOrWhiteSpace(item.Value))
                        text.AppendLine($"- {EscapeInline(item.Key)}: `{EscapeInline(item.Value)}`");
            if (!string.IsNullOrWhiteSpace(validation.StandardOutput))
                text.AppendLine().AppendLine("```text").AppendLine(TruncateFence(validation.StandardOutput)).AppendLine("```");
            if (!string.IsNullOrWhiteSpace(validation.StandardError))
                text.AppendLine().AppendLine("```text").AppendLine(TruncateFence(validation.StandardError)).AppendLine("```");
            text.AppendLine();
        }
        if (tests.Count > 0)
        {
            text.AppendLine("Unverified notes supplied by the agent; these do not count as behavioral evidence:");
            foreach (var test in tests) text.AppendLine($"- {test}");
            text.AppendLine();
        }

        var documentationStatus = claims.Count > 0 ? "yes" : "not applicable";
        text.AppendLine("## Status").AppendLine()
            .AppendLine($"- Documentation grounded: **{documentationStatus}**")
            .AppendLine($"- Compiler verified: **{(compilerVerified ? "yes" : "no")}**")
            .AppendLine($"- Behaviour verified: **{(behavioralValidationVerified ? "yes" : "no")}**")
            .AppendLine()
            .AppendLine("> This report records documentation provenance, compiler evidence and source-bound validation receipts. It does not prove scenarios that were not validated.");
        return text.ToString();
    }

    private static string? ExistingCreatedOn(string path)
    {
        if (!File.Exists(path)) return null;
        foreach (var line in File.ReadLines(path).Take(10))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Created:", StringComparison.OrdinalIgnoreCase))
                return trimmed["Created:".Length..].Trim();
        }
        return null;
    }

    private static string CurrentDate() => DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");

    private static IReadOnlyList<string> Strings(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : Array.Empty<string>();

    private static string EscapeInline(string value) => value.Replace("`", "'");
    private static string EscapeLinkText(string value) => value.Replace("[", "\\[").Replace("]", "\\]");
    private static string FormatQuotation(string value)
        => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\n  > ", StringComparison.Ordinal);
    private static string TruncateFence(string value)
    {
        var safe = value.Replace("```", "'''", StringComparison.Ordinal);
        return safe.Length <= 8000 ? safe : safe[..8000] + Environment.NewLine + "... output truncated ...";
    }

    private sealed record AuditClaim(string Claim, IReadOnlyList<AuditCitation> Evidence, IReadOnlyList<string> Files);
    private sealed record AuditCitation(string EvidenceId, string Quotation);
    private sealed record ResolvedClaim(string Claim, IReadOnlyList<VerifiedFile> Files, IReadOnlyList<ResolvedCitation> Citations);
    private sealed record ResolvedCitation(DocumentationEvidence Evidence, string Quotation);
    private sealed record VerifiedFile(string Path, string Hash);
    private sealed record ManifestFacts(string? Name, string? Application, string? Platform, string? Runtime);
}

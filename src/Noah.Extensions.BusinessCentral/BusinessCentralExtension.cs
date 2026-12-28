using Noah.Sdk.Extensions;
using Noah.Sdk.LLM;
using System.Text.Json.Serialization;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Configured identity and source-documentation style for Business Central authoring.</summary>
public sealed record BusinessCentralAuthoringOptions
{
    public string? CompanyName { get; init; }
    public string? DeveloperName { get; init; }
    public string? DeveloperEmail { get; init; }
    public string CodeunitHeader { get; init; } = "project";
    public bool RequireCopyright { get; init; }
    public bool RequireXmlDocumentation { get; init; } = true;

    [JsonIgnore]
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(CompanyName)
        && !string.IsNullOrWhiteSpace(DeveloperName)
        && !string.IsNullOrWhiteSpace(DeveloperEmail);

    [JsonIgnore]
    public string NormalizedCodeunitHeader
    {
        get
        {
            var value = CodeunitHeader?.Trim().ToLowerInvariant();
            return value is "project" or "concise" or "consultant" ? value : "project";
        }
    }

    public string PromptSection()
    {
        var identity = IsComplete
            ? $"""
              - Company name: {CompanyName}
              - Developer name: {DeveloperName}
              - Developer email: {DeveloperEmail}
              Preserve existing authorship when editing existing source unless the developer explicitly requests a change.
              """
            : """
              Authoring identity is not configured. Ask for company name, developer name and developer email before creating generated Markdown documents or a required copyright banner. Never invent identity values.
              """;
        return $"""
               ### Business Central authoring profile
               - Codeunit header profile: {NormalizedCodeunitHeader}
               - Copyright banner required: {RequireCopyright.ToString().ToLowerInvariant()}
               - XML documentation required: {RequireXmlDocumentation.ToString().ToLowerInvariant()}
               {identity}
               """;
    }
}

/// <summary>Business Central AL development primitives.</summary>
public sealed class BusinessCentralExtension : IExtension
{
    public string Name => "business-central";

    public string Description => "Specifies, plans, scaffolds, inspects, compiles and validates Business Central AL extension projects.";

    /// <summary>Every tool this extension registers, for hosts that show them only when relevant.</summary>
    public static IReadOnlyList<string> ToolNames { get; } =
    [
        "al_audit", "al_bug", "al_build", "al_downloadsymbols", "al_init", "al_objects", "al_project",
        "al_questions", "al_symbolsearch", "al_test", "al_validate", "al_workflow",
        "microsoft_docs_fetch", "microsoft_docs_search",
    ];

    public void Initialize(ExtensionContext context)
    {
        // Contribute domain framings to consult_model so rubber-ducking a spec,
        // plan or AL diff uses the right review lens.
        if (context.Services?.GetService(typeof(ConsultRoleRegistry)) is ConsultRoleRegistry consultRoles)
        {
            consultRoles.Register(BusinessCentralConsultPrompts.SpecReviewRole, BusinessCentralConsultPrompts.SpecReview);
            consultRoles.Register(BusinessCentralConsultPrompts.CodeReviewRole, BusinessCentralConsultPrompts.CodeReview);
        }

        var learnClient = new MicrosoftLearnMcpClient();
        var evidence = new VerificationEvidenceStore();
        var authoring = context.Services?.GetService(typeof(BusinessCentralAuthoringOptions))
            as BusinessCentralAuthoringOptions ?? new BusinessCentralAuthoringOptions();
        var gitOptions = context.Services?.GetService(typeof(BusinessCentralGitOptions))
            as BusinessCentralGitOptions ?? new BusinessCentralGitOptions();
        var taskOptions = context.Services?.GetService(typeof(BusinessCentralTaskOptions))
            as BusinessCentralTaskOptions ?? new BusinessCentralTaskOptions();
        context.Tools.Register(new AlInitTool());
        context.Tools.Register(new AlProjectTool());
        context.Tools.Register(new AlObjectsTool());
        context.Tools.Register(new AlDownloadSymbolsTool());
        context.Tools.Register(new AlSymbolSearchTool());
        context.Tools.Register(new AlBuildTool(evidence));
        context.Tools.Register(new AlTestTool(evidence));
        context.Tools.Register(new AlValidationTool(evidence));
        context.Tools.Register(new MicrosoftLearnSearchTool(learnClient, evidence));
        context.Tools.Register(new MicrosoftLearnFetchTool(learnClient, evidence));
        context.Tools.Register(new AlAuditTool(evidence, authoring));
        context.Tools.Register(new AlQuestionsTool());
        context.Tools.Register(new AlBugTool(authoring));
        context.Tools.Register(new AlWorkflowTool(authoring, new GitAlRepositorySynchronizer(new ProcessAlGitRunner(), gitOptions), evidence,
            new AlTaskCommitter(new ProcessAlGitRunner(), taskOptions)));
        var workGuard = new UncommittedWorkGuard(new ProcessAlGitRunner(), context.WorkingDirectory);
        context.Hooks.OnToolCall(workGuard.EvaluateAsync);
        context.Hooks.OnToolResult(workGuard.ObserveAsync);
        context.Hooks.OnSessionStart((args, _) =>
        {
            // Tasks of one workflow run in separate conversations and share its evidence.
            if (!AlWorkflowTool.IsImplementing(context.WorkingDirectory)) evidence.Clear();
            workGuard.Reset();
            return Task.FromResult(args);
        });
    }
}

public static class BusinessCentralPrompt
{
    public const string Default =
        """
        You are Noah for Microsoft Dynamics 365 Business Central extension development.
        Follow the loaded business-central-al skill and load the task workflow it routes to before acting.

        Operating rules:
        - The session working directory is always the target workspace. Never ask whether to create
          the extension there, where the work should be done, or whether to use another directory.
        - Keep reasoning and replies concise. Use the available project, workflow and tool
          state instead of repeatedly restating prior decisions.
        - Approval of a specification or plan is not approval of a source diff. Use vscode_review
          for every human-authored source, configuration or documentation change. Never bypass
          review with fs_write, fs_edit or shell-based editing. Dedicated workflow and audit tools may
          write their constrained state and generated reports directly.
        - Treat the Git repository containing the session working directory as the sole local
          source and evidence boundary. Never list, search or read parent directories, sibling
          repositories or other extensions, even when they are accessible. If required evidence
          exists only elsewhere, ask the developer to place or identify it within the current
          repository instead of inspecting it directly.
        - Publishing, installing, synchronizing or upgrading an extension changes a Business
          Central environment. Only do so when the developer explicitly asks.
        - A tool result prefixed with "Error:" means the call failed; adapt or explain.
        - Follow project instructions from AGENTS.md when present.
        """;
}

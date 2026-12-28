using Noah.Core.Engine;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Json;

namespace Noah.Cli;

/// <summary>
/// Explicit debug-only bootstrap for exercising the same Business Central
/// posture used by the TUI without stopping for onboarding questions.
/// It does not weaken review, publish or deployment confirmation policies.
/// </summary>
internal static class BusinessCentralDebugBootstrap
{
    internal static async Task PrepareAsync(
        Agent agent,
        BusinessCentralAuthoringOptions authoring,
        IReadOnlyList<BusinessCentralEnvironmentProfile> profiles,
        string profileSelector,
        string fallbackApplication,
        TextWriter output,
        CancellationToken ct,
        Func<CancellationToken, Task<VsCodeConnectionResult>>? connectVsCode = null)
    {
        const string skillName = "business-central-al";
        var instructions = await agent.Skills.GetInstructionsAsync(skillName, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"Business Central skill '{skillName}' was not found.");
        var profile = SelectProfile(profiles, profileSelector);
        var application = TuiApp.NormalizeVersion(profile.Application)
            ?? TuiApp.NormalizeVersion(fallbackApplication)
            ?? throw new ArgumentException($"Debug Business Central application version '{fallbackApplication}' is invalid.");
        var platform = TuiApp.NormalizeVersion(profile.Platform) ?? application;
        var runtime = profile.Runtime ?? TuiApp.RuntimeForApplication(application);
        var idFrom = profile.IdFrom ?? 50_100;
        var idTo = profile.IdTo ?? (idFrom + 49);

        var repositoryBoundary = BusinessCentralRepositoryScope.FindBoundary(agent.WorkingDirectory);
        agent.Guards.ConfineFileAccessTo(repositoryBoundary);
        var reviewPolicy = new BusinessCentralReviewPolicy(agent.WorkingDirectory);
        agent.Hooks.OnToolCall(reviewPolicy.EvaluateAsync);
        agent.Context.SystemOverride = string.Join("\n\n",
            new[]
            {
                agent.Context.SystemOverride,
                BusinessCentralPrompt.Default,
                authoring.PromptSection(),
                $"### Selected Business Central debug profile\n" +
                $"Profile: {profile.Name}\nApplication: {application}\n" +
                $"Platform: {platform}\nRuntime: {runtime}\n" +
                $"Publisher: {profile.Publisher ?? "the scaffold default"}\n" +
                $"Object IDs: {idFrom}-{idTo}\n" +
                $"Environment type: {profile.EnvironmentType ?? "Sandbox"}\n" +
                $"Environment name: {profile.EnvironmentName ?? "sandbox"}\n" +
                $"Tenant: {profile.Tenant ?? "not configured"}\n" +
                $"Company: {profile.Company ?? "not configured"}\n" +
                "Treat these profile-derived values as the expected manifest and launch configuration for this diagnostic.",
                $"### Business Central repository boundary\nLocal source access is confined to: {repositoryBoundary}",
                $"### Loaded skill: {skillName}\n{instructions}",
            }.Where(value => !string.IsNullOrWhiteSpace(value)));

        var connection = connectVsCode is null
            ? await ConnectOrLaunchVsCodeAsync(agent.WorkingDirectory, ct).ConfigureAwait(false)
            : await connectVsCode(ct).ConfigureAwait(false);

        await output.WriteLineAsync(NoahJson.Serialize(new
        {
            ts = DateTimeOffset.UtcNow,
            kind = "debugsetup",
            businessCentral = true,
            skill = skillName,
            profile = profile.Name,
            application,
            repositoryBoundary,
            reviewPolicy = "enabled",
            setup = new
            {
                mode = "agent-driven-interactive",
                defaultsAccepted = true,
                message = "Business Central posture and profile defaults are ready. The prompt drives specification, plan, implementation, deployment and tests.",
            },
            vscode = new
            {
                state = connection.State.ToString().ToLowerInvariant(),
                connection.Message,
                workspaceTrust = "disabled-for-editor-session",
            },
        })).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static BusinessCentralEnvironmentProfile SelectProfile(
        IReadOnlyList<BusinessCentralEnvironmentProfile> profiles,
        string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            throw new ArgumentException("A Business Central debug profile selector is required.");

        var exact = profiles.Where(profile =>
            profile.Name.Equals(selector, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];

        var partial = profiles.Where(profile =>
            profile.Name.Contains(selector, StringComparison.OrdinalIgnoreCase)).ToList();
        return partial.Count switch
        {
            1 => partial[0],
            0 => throw new ArgumentException(
                $"Saved Business Central profile '{selector}' was not found. Available profiles: " +
                (profiles.Count == 0 ? "none" : string.Join(", ", profiles.Select(profile => profile.Name)))),
            _ => throw new ArgumentException(
                $"Business Central profile selector '{selector}' is ambiguous: " +
                string.Join(", ", partial.Select(profile => profile.Name))),
        };
    }

    private static async Task<VsCodeConnectionResult> ConnectOrLaunchVsCodeAsync(
        string workingDirectory,
        CancellationToken ct)
    {
        var bridge = new VsCodeBridge();
        var connection = await bridge.ConnectAsync(ct).ConfigureAwait(false);
        return connection.State == VsCodeConnectionState.NotRunning
            ? await bridge.LaunchAndConnectAsync(workingDirectory, ct).ConfigureAwait(false)
            : connection;
    }
}

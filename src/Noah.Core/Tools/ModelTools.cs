using System.Text.Json;
using Noah.Core.Engine;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tools;

/// <summary>
/// Built-in tool: ask a second configured model for a critique, second opinion
/// or answer (rubber-ducking). The consultant runs one text-only turn — it
/// cannot see this conversation or call tools — and its reply is returned to the
/// calling model as an ordinary tool result. If the consultant returns a transient
/// HTTP failure, the active model gets one fallback attempt.
/// </summary>
public sealed class ConsultModelTool : ITool
{
    private readonly ModelCatalog _catalog;
    private readonly Func<string?> _activeProfile;
    private readonly ConsultRoleRegistry _roles;
    private readonly Func<ILLMClient>? _activeClient;
    private readonly Func<LlmProviderOptions>? _activeOptions;

    public ConsultModelTool(
        ModelCatalog catalog,
        Func<string?> activeProfile,
        ConsultRoleRegistry roles,
        Func<ILLMClient>? activeClient = null,
        Func<LlmProviderOptions>? activeOptions = null)
    {
        _catalog = catalog;
        _activeProfile = activeProfile;
        _roles = roles;
        _activeClient = activeClient;
        _activeOptions = activeOptions;
    }

    public ToolSchema Schema { get; } = new(
        "consult_model",
        "Asks a second configured model for a critique, second opinion or answer. Use for " +
        "rubber-ducking a plan, design or tricky problem. Put all needed context in 'prompt' — " +
        "the consultant cannot see this conversation or use tools. Use 'role' to select a " +
        "domain framing contributed by a loaded extension (for example 'spec-review'); " +
        "otherwise a generic review framing is used. Transient provider failures fall back " +
        "once to the active model.",
        JsonDocument.Parse("""
            {"type":"object","properties":{"prompt":{"type":"string","description":"The question or proposal, with all context the consultant needs."},"model":{"type":"string","description":"Optional consultant profile name; defaults to the configured consult model."},"role":{"type":"string","description":"Optional consultant framing, e.g. 'spec-review' from a loaded extension; defaults to a generic review."},"system":{"type":"string","description":"Optional system instruction override for the consultant."}},"required":["prompt"]}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var prompt = arguments.TryGetProperty("prompt", out var promptElement) ? promptElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(prompt))
            return ToolResult.Fail("The 'prompt' argument is required.");

        var role = arguments.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
        var systemOverride = arguments.TryGetProperty("system", out var systemElement) ? systemElement.GetString() : null;

        // An explicit system prompt wins; otherwise the named role, else default.
        string? systemPrompt = systemOverride;
        if (string.IsNullOrWhiteSpace(systemPrompt))
        {
            systemPrompt = _roles.Resolve(role);
            if (systemPrompt is null)
                return ToolResult.Fail(
                    $"Unknown consult role '{role}'. Available roles: {string.Join(", ", _roles.Names)}.");
        }

        var requested = arguments.TryGetProperty("model", out var modelElement) ? modelElement.GetString() : null;
        var name = _catalog.ResolveConsult(requested, _activeProfile());
        if (name is null)
            return ToolResult.Fail(
                "No consultant model is configured. Add a 'models' map (and optional 'consultModel') to .noah/config.json.");

        var options = _catalog.Options(name)!;
        var client = _catalog.Client(name)!;
        var request = new ChatRequest(
            new[]
            {
                ChatMessage.System(systemPrompt),
                ChatMessage.User(prompt!),
            },
            Array.Empty<ToolSchema>(),
            options);

        ChatMessage response;
        try
        {
            response = await client.CompleteAsync(request, null, ct).ConfigureAwait(false);
        }
        catch (LlmProviderException ex) when (TransientRetry.IsTransient(ex.StatusCode) && CanUseActiveFallback(name, client))
        {
            var fallbackClient = _activeClient!();
            var fallbackOptions = _activeOptions!();
            var fallbackRequest = request with { Options = fallbackOptions };
            response = await fallbackClient.CompleteAsync(fallbackRequest, null, ct).ConfigureAwait(false);

            var fallbackLabel = _activeProfile() is { } profile
                ? $"profile '{profile}' ({fallbackOptions.Model})"
                : $"active model ({fallbackOptions.Model})";
            var roleLabel = string.IsNullOrWhiteSpace(role) ? string.Empty : $" [{role}]";
            return ToolResult.Ok(
                $"Consultant '{name}' ({options.Model}) returned HTTP {(int)ex.StatusCode}; " +
                $"fell back to {fallbackLabel}{roleLabel}:\n\n{response.Content ?? string.Empty}");
        }

        var label = string.IsNullOrWhiteSpace(role) ? string.Empty : $" [{role}]";
        return ToolResult.Ok(
            $"Consultant '{name}' ({options.Model}){label} replied:\n\n{response.Content ?? string.Empty}");
    }

    private bool CanUseActiveFallback(string consultantName, ILLMClient consultantClient)
    {
        if (_activeClient is null || _activeOptions is null) return false;
        if (string.Equals(consultantName, _activeProfile(), StringComparison.OrdinalIgnoreCase)) return false;
        return !ReferenceEquals(consultantClient, _activeClient());
    }
}

/// <summary>
/// Built-in tool: switch the active model to a named profile. The change
/// applies from the next model request onward.
/// </summary>
public sealed class SwitchModelTool : ITool
{
    private readonly ModelCatalog _catalog;
    private readonly Action<string> _switchModel;

    public SwitchModelTool(ModelCatalog catalog, Action<string> switchModel)
    {
        _catalog = catalog;
        _switchModel = switchModel;
    }

    public ToolSchema Schema { get; } = new(
        "switch_model",
        "Switches the active model to a named profile from configuration. Use when a task is " +
        "better served by another model. Applies to subsequent requests.",
        JsonDocument.Parse("""
            {"type":"object","properties":{"name":{"type":"string","description":"Profile name from the configured models map."}},"required":["name"]}
            """));

    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var name = arguments.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
        if (!_catalog.Contains(name))
            return Task.FromResult(ToolResult.Fail(
                $"Unknown model profile. Available profiles: {string.Join(", ", _catalog.Names)}."));

        _switchModel(name!);
        return Task.FromResult(ToolResult.Ok(
            $"Active model switched to profile '{name}' ({_catalog.Options(name!)!.Model})."));
    }
}

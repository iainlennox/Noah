namespace Noah.Sdk.LLM;

/// <summary>
/// Named system prompts for <c>consult_model</c>. The core seeds a generic
/// <c>review</c> role; extensions register domain roles (for example Business
/// Central's <c>spec-review</c>) so domain framing lives with the extension
/// rather than in the core tool.
/// </summary>
public sealed class ConsultRoleRegistry
{
    public const string DefaultRole = "review";

    private readonly Dictionary<string, string> _roles = new(StringComparer.OrdinalIgnoreCase);

    public ConsultRoleRegistry()
    {
        Register(DefaultRole,
            "You are a rigorous second-opinion consultant. Review the request critically. " +
            "Surface risks, incorrect assumptions, edge cases and simpler alternatives. " +
            "Ask at most two clarifying questions when needed. Be concise and specific; " +
            "do not restate the request back.");
    }

    public IReadOnlyList<string> Names => _roles.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    public void Register(string name, string systemPrompt)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A role name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(systemPrompt)) throw new ArgumentException("A system prompt is required.", nameof(systemPrompt));
        _roles[name] = systemPrompt;
    }

    public bool Contains(string? name) => !string.IsNullOrWhiteSpace(name) && _roles.ContainsKey(name);

    /// <summary>
    /// The prompt for a role, or the default role when <paramref name="name"/>
    /// is empty. Returns null when an unknown role was explicitly requested.
    /// </summary>
    public string? Resolve(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? _roles[DefaultRole]
            : _roles.TryGetValue(name, out var prompt) ? prompt : null;
}

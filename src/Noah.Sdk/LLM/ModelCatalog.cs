namespace Noah.Sdk.LLM;

/// <summary>A configured model profile, as surfaced to the user interface.</summary>
public sealed record ModelProfileInfo(string Name, string Model, bool Active);

/// <summary>
/// A named set of provider profiles the agent can switch between at runtime,
/// plus the factory that turns a profile into a streaming client. Clients are
/// created lazily and cached per profile. Profiles are optional: a harness can
/// run with a single client and an empty catalog.
/// </summary>
public sealed class ModelCatalog
{
    private readonly Func<LlmProviderOptions, ILLMClient> _factory;
    private readonly Dictionary<string, LlmProviderOptions> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ILLMClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public ModelCatalog(Func<LlmProviderOptions, ILLMClient> factory, string? consultModel = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        ConsultModel = string.IsNullOrWhiteSpace(consultModel) ? null : consultModel;
    }

    /// <summary>Preferred profile for <c>consult_model</c> when none is named.</summary>
    public string? ConsultModel { get; }

    public IReadOnlyList<string> Names => _profiles.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    public bool Contains(string? name) => !string.IsNullOrWhiteSpace(name) && _profiles.ContainsKey(name);

    public void Add(string name, LlmProviderOptions options)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A profile name is required.", nameof(name));
        _profiles[name] = options;
        _clients.Remove(name);
    }

    public LlmProviderOptions? Options(string? name)
        => !string.IsNullOrWhiteSpace(name) && _profiles.TryGetValue(name, out var options) ? options : null;

    /// <summary>The cached client for a profile, created on first use.</summary>
    public ILLMClient? Client(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !_profiles.TryGetValue(name, out var options)) return null;
        if (_clients.TryGetValue(name, out var cached)) return cached;
        var client = _factory(options);
        _clients[name] = client;
        return client;
    }

    /// <summary>Builds a client for options that are not (yet) a named profile.</summary>
    public ILLMClient CreateClient(LlmProviderOptions options) => _factory(options);

    /// <summary>
    /// Picks the profile to consult: the explicitly requested one, else the
    /// configured consult model, else the first profile that is not active.
    /// </summary>
    public string? ResolveConsult(string? requested, string? active)
    {
        if (Contains(requested)) return requested;
        if (Contains(ConsultModel)) return ConsultModel;
        foreach (var name in Names)
            if (!string.Equals(name, active, StringComparison.OrdinalIgnoreCase))
                return name;
        return Names.FirstOrDefault();
    }
}

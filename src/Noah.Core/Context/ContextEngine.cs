using System.Text;
using Noah.Sdk.Context;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Context;

/// <summary>
/// Progressive-disclosure context assembler. Builds the layered system envelope
/// (baseline, project overrides, skills catalog) and applies dynamic context
/// transformers plus hook-driven compaction before each model turn.
/// </summary>
public sealed class ContextEngine : IContextWindowControl
{
    private readonly ProjectInstructions? _project;
    private readonly ISkillProvider _skills;
    private readonly List<IContextCompactor> _compactors = new();
    private readonly List<IContextTransformer> _transformers = new();

    private const int MaxCompactionPasses = 4;
    private const int RepeatedResultMinLength = 400;
    private long _contextWindowTokens = 128_000;
    private double _tokenRatio = 1;

    /// <summary>Compaction threshold, never above <see cref="ContextLimitTokens"/>.</summary>
    public long ContextWindowTokens
    {
        get => ContextLimitTokens is { } limit ? Math.Min(_contextWindowTokens, limit) : _contextWindowTokens;
        set => _contextWindowTokens = value;
    }

    /// <summary>Hard limit of the active model (prompt plus output), or null when unknown.</summary>
    public long? ContextLimitTokens { get; private set; }

    /// <summary>
    /// Applies the active model's hard limit and forgets usage observed from the
    /// previous model, whose tokenizer may differ.
    /// </summary>
    public void SetModelLimit(long? limitTokens)
    {
        ContextLimitTokens = limitTokens;
        _tokenRatio = 1;
    }

    public long IncreaseTo(long requestedTokens)
    {
        if (requestedTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedTokens), "The context window must be positive.");
        _contextWindowTokens = Math.Max(_contextWindowTokens, requestedTokens);
        return ContextWindowTokens;
    }

    public string? SystemOverride { get; set; }

    /// <summary>Session working directory, surfaced to the model so it never has to guess paths.</summary>
    public string WorkingDirectory { get; set; } = Environment.CurrentDirectory;

    public ContextEngine(ProjectInstructions? project, ISkillProvider? skills)
    {
        _project = project;
        _skills = skills ?? new EmptySkillProvider();
    }

    public IReadOnlyList<IContextTransformer> Transformers => _transformers;
    public IReadOnlyList<IContextCompactor> Compactors => _compactors;

    public void AddTransformer(IContextTransformer transformer) => _transformers.Add(transformer);

    public void AddCompactor(IContextCompactor compactor) => _compactors.Add(compactor);

    /// <summary>Layer 1-3: baseline, project instructions, skills catalog.</summary>
    public async Task<IList<ChatMessage>> BuildSystemLayerAsync(CancellationToken ct)
    {
        var list = new List<ChatMessage>();

        // 1. Minimal baseline (or SYSTEM.md / --system override).
        var system = SystemOverride ?? _project?.SystemContent;
        var replace = system?.TrimStart().StartsWith("#replace", StringComparison.OrdinalIgnoreCase) == true;
        if (replace)
            system = system![8..].TrimStart('\r', '\n', ' ');
        list.Add(ChatMessage.System(string.IsNullOrWhiteSpace(system) ? SystemPrompts.Minimal : system));

        // 1b. Environment context. The model must never have to guess where it
        // runs; every relative fs_* / shell path resolves against this directory.
        // Explicit persona overrides or SYSTEM.md #replace take full ownership of
        // the prompt, so this factual layer is only added under the default baseline.
        if (SystemOverride is null && string.IsNullOrWhiteSpace(_project?.SystemContent))
        {
            list.Add(ChatMessage.System(
                "### Environment\n" +
                $"Working directory: {WorkingDirectory}\n" +
                "Relative fs_* paths and the shell tool's cwd resolve against this directory."));
        }

        // 2. Project instructions (AGENTS.md).
        if (!replace && _project?.AgentsContent is { Length: > 0 } agents)
            list.Add(ChatMessage.System(agents));

        // 3. On-demand capabilities catalog.
        var skills = _skills.ListSkills();
        if (skills.Count > 0)
        {
            var sb = new StringBuilder(SystemPrompts.SkillCatalog);
            foreach (var skill in skills)
                sb.AppendLine($"- {skill.Name}: {skill.Description}");
            list.Add(ChatMessage.System(sb.ToString()));
        }

        return await Task.FromResult(list);
    }

    /// <summary>Full request context: system layer + transformer-modified history.</summary>
    public async Task<IList<ChatMessage>> PrepareAsync(IReadOnlyList<ChatMessage> history, CancellationToken ct)
    {
        var system = await BuildSystemLayerAsync(ct).ConfigureAwait(false);
        var work = new List<ChatMessage>(history);
        foreach (var transformer in _transformers)
            work = new List<ChatMessage>(await transformer.TransformAsync(work, ct).ConfigureAwait(false));
        var result = new List<ChatMessage>(system);
        result.AddRange(work);
        return result;
    }

    public long EstimateTokens(IReadOnlyList<ChatMessage> messages) => TokenEstimator.Estimate(messages);

    /// <summary>Estimated size of a whole request, calibrated by observed usage.</summary>
    public long EstimateRequestTokens(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSchema> tools)
        => (long)((TokenEstimator.Estimate(messages) + TokenEstimator.Estimate(tools)) * _tokenRatio);

    /// <summary>
    /// Returns a compacted history when the estimate exceeds the window, or
    /// <see langword="null"/> when no compaction is needed.
    /// </summary>
    public async Task<IReadOnlyList<ChatMessage>?> TryCompactAsync(IReadOnlyList<ChatMessage> history, CancellationToken ct)
    {
        var tokens = TokenEstimator.Estimate(history);
        if (tokens < ContextWindowTokens) return null;
        foreach (var compactor in _compactors)
        {
            if (compactor.ShouldCompact(history, tokens, ContextWindowTokens))
                return await compactor.CompactAsync(history, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>
    /// Compacts like <see cref="TryCompactAsync(IReadOnlyList{ChatMessage}, CancellationToken)"/>
    /// and, when the model's hard limit is known, also until the whole request
    /// (system layer, tool schemas, history and reserved output) fits within it.
    /// Aims for half the limit: a request that only just fits is compacted again
    /// after the next tool result, and each compaction discards the prompt cache.
    /// </summary>
    public async Task<IReadOnlyList<ChatMessage>?> TryCompactAsync(
        IReadOnlyList<ChatMessage> history,
        IReadOnlyList<ToolSchema> tools,
        int maxOutputTokens,
        CancellationToken ct)
    {
        if (ContextLimitTokens is not { } limit)
            return await TryCompactAsync(history, ct).ConfigureAwait(false);

        var system = await BuildSystemLayerAsync(ct).ConfigureAwait(false);
        var overhead = TokenEstimator.Estimate(system.ToList()) + TokenEstimator.Estimate(tools);
        var reserve = Math.Min(maxOutputTokens, limit / 4);

        var estimate = TokenEstimator.Estimate(history);
        if (Fits(estimate) && estimate < ContextWindowTokens) return null;

        var target = HistoryBudget(0.5);
        var acceptable = HistoryBudget(0.7);

        IReadOnlyList<ChatMessage>? result = null;
        var current = history;
        if (DropRepeatedResults(history) is { } deduplicated)
        {
            result = current = deduplicated;
            estimate = TokenEstimator.Estimate(current);
            if (estimate <= target) return result;
        }

        // A lone message has nothing older to condense.
        for (var pass = 0; pass < MaxCompactionPasses && current.Count > 1; pass++)
        {
            if (pass > 0 && estimate <= acceptable) break;

            var compactor = _compactors.FirstOrDefault(c => c.ShouldCompact(current, estimate, ContextWindowTokens));
            if (compactor is null) break;
            // Only the first pass works on what the model was sent; later ones are already condensed.
            var next = pass == 0
                ? await compactor.CompactAsync(current, target, Sent(), ct).ConfigureAwait(false)
                : await compactor.CompactAsync(current, target, ct).ConfigureAwait(false);
            // Stop when compaction no longer helps, rather than summarizing summaries.
            var nextEstimate = TokenEstimator.Estimate(next);
            if (nextEstimate >= estimate) break;
            result = current = next;
            estimate = nextEstimate;
        }

        // Several large results from one step can still be too much together.
        for (var cap = limit / 8; cap >= 256 && !Fits(estimate); cap /= 2)
        {
            current = current
                .Select(m => m is { Role: MessageRole.Tool, Content: { } content }
                    ? m with { Content = ToolResultTrimmer.Trim(content, cap) }
                    : m)
                .ToList();
            var trimmed = TokenEstimator.Estimate(current);
            if (trimmed < estimate) result = current;
            estimate = trimmed;
        }
        return result;

        bool Fits(long tokens) => (overhead + tokens) * _tokenRatio + reserve <= limit;

        SentConversation Sent() => new(
            system.ToList(), history, tools, (long)((limit - reserve) / _tokenRatio) - overhead);

        // History tokens that keep the whole request within a share of the limit.
        long HistoryBudget(double share)
        {
            var budget = Math.Min(limit * share / _tokenRatio - overhead, ContextWindowTokens * share);
            return (long)Math.Max(budget, limit / 8.0 / _tokenRatio);
        }
    }

    /// <summary>
    /// Shortens a tool result that would take more than a quarter of the model's
    /// hard limit. Unchanged when it fits, or when the limit is unknown.
    /// </summary>
    public string FitToolResult(string text)
        => ContextLimitTokens is { } limit
            ? ToolResultTrimmer.Trim(text, (long)(limit / 4 / _tokenRatio))
            : text;

    /// <summary>
    /// Replaces large tool results that a later call returned again unchanged,
    /// such as a file read twice. Returns null when there are none.
    /// </summary>
    private static IReadOnlyList<ChatMessage>? DropRepeatedResults(IReadOnlyList<ChatMessage> history)
    {
        var seen = new HashSet<(string?, string)>();
        List<ChatMessage>? result = null;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var message = history[i];
            if (message.Role != MessageRole.Tool || message.Content is not { Length: >= RepeatedResultMinLength } content)
                continue;
            if (seen.Add((message.Name, content))) continue;
            result ??= new List<ChatMessage>(history);
            result[i] = message with { Content = "[Omitted: a later call returned this same result.]" };
        }
        return result;
    }

    /// <summary>
    /// Calibrates the estimator against the prompt size the provider reported.
    /// Only ever scales estimates up: some providers exclude cached tokens.
    /// </summary>
    public void ObserveUsage(IReadOnlyList<ChatMessage> sent, IReadOnlyList<ToolSchema> tools, int inputTokens)
    {
        var estimate = TokenEstimator.Estimate(sent) + TokenEstimator.Estimate(tools);
        if (inputTokens <= 0 || estimate <= 0) return;
        _tokenRatio = Math.Clamp((double)inputTokens / estimate, 1, 3);
    }
}

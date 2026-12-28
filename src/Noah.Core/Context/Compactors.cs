using System.Text;
using Noah.Core.Engine;
using Noah.Sdk.Context;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Context;

/// <summary>
/// Fallback compactor: drops the oldest messages once the window is exceeded,
/// replacing them with a synthetic marker so the model knows history is missing.
/// </summary>
public sealed class TruncationCompactor : IContextCompactor
{
    private static readonly long KeepTokens = 8_000;

    public string Name => "truncate";

    public bool ShouldCompact(IReadOnlyList<ChatMessage> messages, long estimatedTokens, long limitTokens)
        => true;

    public Task<IReadOnlyList<ChatMessage>> CompactAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
        => CompactAsync(messages, KeepTokens, ct);

    public Task<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, CancellationToken ct)
    {
        long acc = 0;
        var start = messages.Count;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (acc + TokenEstimator.Estimate(new[] { messages[i] }) > targetTokens) break;
            acc += TokenEstimator.Estimate(new[] { messages[i] });
            start = i;
        }

        // A provider rejects an orphaned tool result. If the token boundary
        // lands inside a tool exchange, retain the matching assistant call too.
        // The newest message is kept even when it alone exceeds the target.
        start = SafeTailStart(messages, Math.Min(start, messages.Count - 1));
        var keep = messages.Skip(start).ToList();
        var dropped = messages.Count - keep.Count;
        if (dropped > 0)
        {
            var marker = ChatMessage.System(
                $"### Compaction (truncate)\n{dropped} earlier messages were dropped to stay within the context window.");
            keep.Insert(0, marker with { Synthetic = true });
        }
        return Task.FromResult<IReadOnlyList<ChatMessage>>(keep);
    }

    internal static int SafeTailStart(IReadOnlyList<ChatMessage> messages, int start)
    {
        start = Math.Clamp(start, 0, messages.Count);
        while (start > 0 && start < messages.Count && messages[start].Role == MessageRole.Tool)
            start--;
        return start;
    }
}

/// <summary>
/// Preferred compactor: summarizes the oldest half of history via the model.
/// Hook-driven compaction modules can be added that do code-aware or
/// topic-aware summarization instead.
/// </summary>
public sealed class SummarizingCompactor : IContextCompactor
{
    private readonly ILLMClient _llm;
    private readonly LlmProviderOptions _options;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    // Asked simply for a summary, a small reasoning model spends most of its reply planning
    // one, repeats the task, and is cut off before it reaches the files.
    private const string Instructions =
        "Another developer will carry on from here and will see only what you write now. " +
        "Write what they need to finish without reading the same files again, in at most 600 words. " +
        "Write it straight away, without planning or drafting it first.\n" +
        "1. Progress: what is done, what is left, decisions, constraints and commands that work. A few lines.\n" +
        "2. Files already read: each path with the exact details later work needs from it: " +
        "type, method and property names with their signatures, routes, view and form field names, and test helpers. " +
        "Put the files that matter most to the remaining work first.\n" +
        "Carry over what still matters from any earlier summary. " +
        "Do not add anything that is not present.";
    private const string RequestIsKept = " They already have the user's latest request word for word, so do not repeat it.";
    private const string Prompt = "Condense the following conversation. " + Instructions;
    private const string ContinuedPrompt =
        "Pause the task and do not call any tools in this reply. Condense the conversation above. " + Instructions;

    /// <summary>
    /// The client currently serving the conversation, when the user can switch models.
    /// Another model has none of it cached, so it is sent a transcript instead.
    /// </summary>
    public Func<ILLMClient>? ActiveClient { get; init; }

    public string Name => "summarize";

    public SummarizingCompactor(ILLMClient llm, LlmProviderOptions options, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _retryDelays = retryDelays ?? [];
        _llm = llm;
        _options = options;
    }

    public bool ShouldCompact(IReadOnlyList<ChatMessage> messages, long estimatedTokens, long limitTokens)
        => true;

    public async Task<IReadOnlyList<ChatMessage>> CompactAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
    {
        var split = Math.Max(1, messages.Count / 2);
        split = TruncationCompactor.SafeTailStart(messages, split);
        return await SummarizeAsync(messages, split, null, false, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps the newest messages that fit the target, leaving room for the
    /// summary, and repeats the current user request verbatim so that the task
    /// survives however much of the work since then is condensed.
    /// </summary>
    public Task<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, CancellationToken ct)
        => CondenseAsync(messages, targetTokens, null, ct);

    public Task<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, SentConversation sent, CancellationToken ct)
        => CondenseAsync(messages, targetTokens, sent, ct);

    private async Task<IReadOnlyList<ChatMessage>> CondenseAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, SentConversation? sent, CancellationToken ct)
    {
        var requestIndex = messages.Count - 1;
        while (requestIndex >= 0 && messages[requestIndex].Role != MessageRole.User) requestIndex--;
        var request = requestIndex >= 0 ? messages[requestIndex] : null;
        var requestTokens = request is null ? 0 : TokenEstimator.Estimate(new[] { request });
        // An oversized request (a pasted file, say) is summarized like the rest.
        if (requestTokens > targetTokens / 4) (request, requestTokens) = (null, 0);

        var budget = targetTokens - targetTokens / 4 - requestTokens;
        var split = messages.Count;
        for (long kept = 0; split > 0; split--)
        {
            kept += TokenEstimator.Estimate(new[] { messages[split - 1] });
            if (kept > budget) break;
        }
        // Never separate tool results from their call: drop the partial exchange,
        // unless it is the newest one, which the model has yet to act on.
        while (split < messages.Count && messages[split].Role == MessageRole.Tool) split++;
        if (split >= messages.Count)
            split = TruncationCompactor.SafeTailStart(messages, messages.Count - 1);

        var older = messages.Take(split).Where(m => !m.Synthetic && !ReferenceEquals(m, request));
        if (!older.Any()) return messages;
        return await SummarizeAsync(messages, split, requestIndex < split ? request : null, request is not null, sent, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ChatMessage>> SummarizeAsync(
        IReadOnlyList<ChatMessage> messages, int split, ChatMessage? request, bool requestIsKept, SentConversation? sent, CancellationToken ct)
    {
        var toSummarize = messages.Take(split).ToList();
        var keep = messages.Skip(split).ToList();
        if (request is not null) keep.Insert(0, request);

        var note = requestIsKept ? RequestIsKept : string.Empty;
        string head;
        try
        {
            var summary = await ContinueForSummaryAsync(split, note, sent, ct).ConfigureAwait(false)
                ?? await AskAsync(
                    [ChatMessage.System(Prompt + note), ChatMessage.User(FitTranscript(toSummarize))], [], ct).ConfigureAwait(false);
            head = string.IsNullOrWhiteSpace(summary.Content)
                ? DescribeLoss(split, "the summary was empty")
                : $"### Compaction (summarized)\n{summary.Content}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep the tail, and say so: silence would look like the work never happened.
            head = DescribeLoss(split, ex.Message);
        }

        return new[] { ChatMessage.System(head) with { Synthetic = true } }.Concat(keep).ToList();
    }

    /// <summary>
    /// Asks for the summary as the next message of the conversation itself. A local model
    /// then reads only the question, not thousands of tokens it has just worked through.
    /// Returns null when that is not possible or gives no summary.
    /// </summary>
    private async Task<ChatMessage?> ContinueForSummaryAsync(
        int split, string note, SentConversation? sent, CancellationToken ct)
    {
        if (sent is null || (ActiveClient is not null && !ReferenceEquals(ActiveClient(), _llm))) return null;
        var question = ChatMessage.User(ContinuedPrompt + note);
        var older = sent.History.Take(split).ToList();
        if (TokenEstimator.Estimate(older) + TokenEstimator.Estimate(new[] { question }) > sent.HistoryBudget) return null;
        try
        {
            // The tools must stay: they come before the conversation in the model's cache.
            var summary = await AskAsync([.. sent.System, .. older, question], sent.Tools, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(summary.Content) ? null : summary;
        }
        catch (LlmProviderException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // Refused, most likely because it was estimated too small. The transcript is cut to fit.
            return null;
        }
    }

    private Task<ChatMessage> AskAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSchema> tools, CancellationToken ct)
        => TransientRetry.RunAsync(
            () => _llm.CompleteAsync(new ChatRequest(messages, tools, _options), null, ct), _retryDelays, null, ct);

    private static string DescribeLoss(int count, string reason)
        => $"### Compaction (summary failed)\n{count} earlier messages were dropped to stay within the context window, " +
           $"and they could not be summarized: {(reason.Length <= 200 ? reason : reason[..200])}. " +
           "Files may already have been changed, so check before redoing work.";

    /// <summary>
    /// The transcript, shortened until the summary request fits the model. A new turn starts
    /// from the whole saved conversation, which can be several times larger than the limit;
    /// sent whole, the request is refused and everything in it is lost.
    /// </summary>
    private string FitTranscript(IReadOnlyList<ChatMessage> messages)
    {
        var text = PlainTranscript(messages);
        if (_options.ContextLimit is not { } limit) return text;
        // The estimate can be low, so leave some room.
        var budget = (long)((limit - Math.Min(_options.MaxTokens, limit / 4)) * 0.75) - TokenEstimator.Estimate(Prompt + RequestIsKept);
        for (var cap = budget / 8; cap >= 64 && TokenEstimator.Estimate(text) > budget; cap /= 2)
        {
            var perMessage = cap;
            text = PlainTranscript(messages, part => ToolResultTrimmer.Trim(part, perMessage));
        }
        return ToolResultTrimmer.Trim(text, budget);
    }

    /// <summary>
    /// Summarization is a new model task, not a continuation of the original
    /// tool protocol. Flattening avoids incomplete tool-call sequences and is
    /// accepted consistently by OpenAI-compatible and Anthropic providers.
    /// </summary>
    private static string PlainTranscript(IReadOnlyList<ChatMessage> messages, Func<string, string>? shorten = null)
    {
        shorten ??= part => part;
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            text.Append('[').Append(message.Role.ToString().ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(message.Name)) text.Append(':').Append(message.Name);
            text.AppendLine("]");

            if (!string.IsNullOrEmpty(message.Content)) text.AppendLine(shorten(message.Content));
            if (message.ToolCalls is not null)
            {
                foreach (var call in message.ToolCalls)
                    text.Append("tool call ").Append(call.Name).Append(": ").AppendLine(shorten(call.ArgumentsJson));
            }
            text.AppendLine();
        }
        return text.ToString();
    }
}

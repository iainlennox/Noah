using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Sdk.Context;

/// <summary>
/// Dynamic context hook. Extensions use these to inspect and transform the
/// message list before a turn (RAG injection, long-term memory, synthetic
/// context, etc.).
/// </summary>
public interface IContextTransformer
{
    string Name { get; }

    Task<IList<ChatMessage>> TransformAsync(IList<ChatMessage> messages, CancellationToken ct);
}

/// <summary>
/// Hook-driven context compaction. The context engine consults every registered
/// compactor near the token ceiling and applies whichever one fires.
/// </summary>
public interface IContextCompactor
{
    string Name { get; }

    bool ShouldCompact(IReadOnlyList<ChatMessage> messages, long estimatedTokens, long limitTokens);

    Task<IReadOnlyList<ChatMessage>> CompactAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct);

    /// <summary>
    /// Compacts towards an estimated size. Used when the model's hard limit is
    /// known; compactors that cannot aim for a size may ignore the target.
    /// </summary>
    Task<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, CancellationToken ct)
        => CompactAsync(messages, ct);

    /// <summary>
    /// Compacts towards an estimated size, knowing what the model was last sent. A
    /// compactor that asks the model for a summary can continue that conversation, which
    /// the provider has cached, rather than have it read again.
    /// </summary>
    Task<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages, long targetTokens, SentConversation sent, CancellationToken ct)
        => CompactAsync(messages, targetTokens, ct);
}

/// <summary>
/// The conversation as the model has seen it. <see cref="History"/> matches the messages
/// being compacted one for one, but before any were shortened. <see cref="HistoryBudget"/>
/// is the estimated size of history the model can take with the rest of the request.
/// </summary>
public sealed record SentConversation(
    IReadOnlyList<ChatMessage> System,
    IReadOnlyList<ChatMessage> History,
    IReadOnlyList<ToolSchema> Tools,
    long HistoryBudget);

/// <summary>
/// Lets an extension raise the active compaction threshold for a workflow that
/// needs more context. Implementations never reduce an already larger window, and
/// return the effective window, which may be capped by the model's hard limit.
/// </summary>
public interface IContextWindowControl
{
    long ContextWindowTokens { get; }

    long IncreaseTo(long requestedTokens);
}

/// <summary>
/// A capability package disclosed progressively (on demand) rather than loaded
/// into the system prompt eagerly.
/// </summary>
public sealed record SkillDescriptor(string Name, string Description, string Path);

public interface ISkillProvider
{
    IReadOnlyList<SkillDescriptor> ListSkills();

    Task<string?> GetInstructionsAsync(string name, CancellationToken ct);
}

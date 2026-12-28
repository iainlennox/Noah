namespace Noah.Sdk.Session;

/// <summary>
/// Immutable description of a session-tree node, used for navigation and
/// export without exposing the mutable message storage.
/// </summary>
public sealed record TreeNodeInfo(
    Guid Id,
    Guid? ParentId,
    string? BranchLabel,
    int MessageCount,
    DateTimeOffset CreatedAtUtc);
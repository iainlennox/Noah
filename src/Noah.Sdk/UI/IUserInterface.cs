namespace Noah.Sdk.UI;

/// <summary>
/// <c>ctx.ui.*</c> abstraction. Extensions and tools interact with the active
/// interface through this layer, which decouples them from the concrete
/// rendering surface (TUI, CLI, RPC, or headless).
/// </summary>
public interface IUserInterface
{
    /// <summary>
    /// Whether this surface can pause execution and collect a deliberate answer
    /// from a person. Headless implementations remain non-interactive by default.
    /// </summary>
    bool IsInteractive => false;

    Task<bool> ConfirmAsync(string message, CancellationToken ct = default);

    Task<string> InputAsync(string prompt, string? defaultValue = null, CancellationToken ct = default);

    Task<T> SelectAsync<T>(string prompt, IReadOnlyList<T> options, CancellationToken ct = default) where T : notnull;

    Task NotifyAsync(string message, CancellationToken ct = default);

    Task<string?> EditAsync(string initialContent = "", CancellationToken ct = default);
}

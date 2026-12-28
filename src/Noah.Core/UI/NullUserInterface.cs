using Noah.Sdk.UI;

namespace Noah.Core.UI;

/// <summary>
/// Headless default for <see cref="IUserInterface"/>: answers auto-confirm and
/// returns defaults so the core runs unattended (scripts, CI, RPC).
/// </summary>
public sealed class NullUserInterface : IUserInterface
{
    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default)
        => Task.FromResult(true);

    public Task<string> InputAsync(string prompt, string? defaultValue = null, CancellationToken ct = default)
        => Task.FromResult(defaultValue ?? string.Empty);

    public Task<T> SelectAsync<T>(string prompt, IReadOnlyList<T> options, CancellationToken ct = default) where T : notnull
        => Task.FromResult(options.FirstOrDefault()!);

    public Task NotifyAsync(string message, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task<string?> EditAsync(string initialContent = "", CancellationToken ct = default)
        => Task.FromResult<string?>(initialContent);
}
using Spectre.Console;
using Noah.Core.Context;
using Noah.Core.UI;

namespace Noah.Cli;

/// <summary>
/// Implementation of the <c>ctx.ui.*</c> abstraction backed by Spectre.Console.
/// Used by tools/extensions for confirm, select, input and notify.
/// </summary>
public sealed class SpectreUserInterface : Noah.Sdk.UI.IUserInterface
{
    public bool IsInteractive => true;

    internal Action? BeforePrompt { get; set; }
    internal Action? AfterPrompt { get; set; }
    internal Func<string, CancellationToken, Task<bool>>? ConfirmHandler { get; set; }
    internal Func<string, string?, CancellationToken, Task<string>>? InputHandler { get; set; }
    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<int>>? SelectHandler { get; set; }
    internal Func<string, CancellationToken, Task>? NotifyHandler { get; set; }

    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default)
        => ConfirmHandler is null
            ? RunPromptAsync(() => AnsiConsole.Confirm(message), ct)
            : ConfirmHandler(message, ct);

    public Task<string> InputAsync(string prompt, string? defaultValue = null, CancellationToken ct = default)
        => InputHandler is null
            ? RunPromptAsync(() => AnsiConsole.Ask(prompt, defaultValue ?? string.Empty), ct)
            : InputHandler(prompt, defaultValue, ct);

    public async Task<T> SelectAsync<T>(string prompt, IReadOnlyList<T> options, CancellationToken ct = default) where T : notnull
    {
        if (SelectHandler is not null)
        {
            var labels = options.Select(option => option.ToString() ?? string.Empty).ToArray();
            var index = await SelectHandler(prompt, labels, ct).ConfigureAwait(false);
            if (index < 0 || index >= options.Count)
                throw new InvalidOperationException("The interactive selection returned an invalid option.");
            return options[index];
        }

        return await RunPromptAsync(() =>
        {
            var selection = new SelectionPrompt<T>()
                .Title(prompt)
                .PageSize(10)
                .AddChoices(options);
            return AnsiConsole.Prompt(selection);
        }, ct).ConfigureAwait(false);
    }

    public Task NotifyAsync(string message, CancellationToken ct = default)
    {
        if (NotifyHandler is not null) return NotifyHandler(message, ct);
        AnsiConsole.MarkupLine($"[grey]•[/] {MessageEscape(message)}");
        return Task.CompletedTask;
    }

    public async Task<string?> EditAsync(string initialContent = "", CancellationToken ct = default)
    {
        var editor = Environment.GetEnvironmentVariable("NOAH_EDITOR")
            ?? Environment.GetEnvironmentVariable("IRL_EDITOR")
            ?? Environment.GetEnvironmentVariable("EDITOR");
        if (string.IsNullOrWhiteSpace(editor))
        {
            AnsiConsole.MarkupLine("[grey]No $EDITOR configured; returning content unchanged.[/]");
            return initialContent;
        }

        var temp = Path.Combine(Path.GetTempPath(), $"noah-edit-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(temp, initialContent, ct).ConfigureAwait(false);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(editor, $"\"{temp}\"") { UseShellExecute = true };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return initialContent;
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return await File.ReadAllTextAsync(temp, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static string MessageEscape(string message) => message.EscapeMarkup();

    private async Task<T> RunPromptAsync<T>(Func<T> prompt, CancellationToken ct)
    {
        BeforePrompt?.Invoke();
        try
        {
            await Task.Delay(30, ct).ConfigureAwait(false);
            return prompt();
        }
        finally
        {
            AfterPrompt?.Invoke();
        }
    }
}

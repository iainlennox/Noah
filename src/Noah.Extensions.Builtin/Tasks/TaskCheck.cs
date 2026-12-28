using System.Diagnostics;
using System.Text;

namespace Noah.Extensions.Builtin.Tasks;

public sealed record TaskCheckResult(bool Passed, string Output);

/// <summary>Runs the command the user chose to prove that a task is finished.</summary>
public static class TaskCheck
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);
    private const int MaxOutputLength = 12_000;

    /// <summary>The usual test command for the project in a folder, or null when none is recognised.</summary>
    public static string? Suggest(string directory)
    {
        if (Directory.EnumerateFiles(directory).Any(file =>
                Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx" or ".csproj" or ".fsproj"))
            return "dotnet test";
        if (File.Exists(Path.Combine(directory, "package.json"))) return "npm test";
        if (File.Exists(Path.Combine(directory, "Cargo.toml"))) return "cargo test";
        if (File.Exists(Path.Combine(directory, "go.mod"))) return "go test ./...";
        return null;
    }

    public static async Task<TaskCheckResult> RunAsync(
        string command, string directory, CancellationToken ct, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows()) start.Arguments = $"/c {command}";
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(ShellCommand.ForSh(command));
        }

        var output = new StringBuilder();
        void Append(string? line)
        {
            if (line is null) return;
            lock (output) output.AppendLine(line);
        }

        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            process.Start();
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            return new TaskCheckResult(false, $"Timed out after {limit.TotalMinutes:0.#} minutes.\n{Text(output, command, directory)}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new TaskCheckResult(false, ex.Message);
        }

        return new TaskCheckResult(process.ExitCode == 0, $"Exit code {process.ExitCode}\n{Text(output, command, directory)}");
    }

    /// <summary>Keeps both ends: compilers report first errors early and totals late.</summary>
    private static string Text(StringBuilder output, string command, string directory)
    {
        string text;
        lock (output) text = output.ToString().Trim();
        text = CommandOutput.Shorten(text, command, directory);
        var hints = CSharpHints.For(text);
        if (hints.Length > 0) hints = "\n\n" + hints;
        if (text.Length <= MaxOutputLength) return text + hints;
        const int half = MaxOutputLength / 2;
        return $"{text[..half]}\n[... {text.Length - MaxOutputLength} characters left out ...]\n{text[^half..]}{hints}";
    }
}

using System.Diagnostics;
using System.Text.Json;
using Noah.Sdk.Json;

namespace Noah.Cli;

internal enum VsCodeConnectionState
{
    Connected,
    NotRunning,
    ExtensionUnavailable,
    Connecting,
}

/// <param name="ProjectOpen">
/// Whether a VS Code window has Noah's folder open. Null when that is not known, because
/// nothing answered or the installed extension is too old to say.
/// </param>
internal readonly record struct VsCodeConnectionResult(
    VsCodeConnectionState State,
    string Message,
    bool? ProjectOpen = null);

internal readonly record struct VsCodeChangeSignal(string? Workspace, string? ActiveFile, string? Timestamp);

/// <summary>
/// Performs a short, local handshake with the companion VS Code extension.
/// It deliberately checks for a running editor before creating a filesystem
/// handshake request, so Noah never launches VS Code merely to probe it.
/// </summary>
internal sealed class VsCodeBridge
{
    private readonly Func<bool> _isRunning;
    private static readonly TimeSpan OtherWindowsWait = TimeSpan.FromMilliseconds(400);

    private readonly Func<string, bool, bool> _launcher;
    private readonly string _handshakeDirectory;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _launchTimeout;

    public VsCodeBridge()
        : this(IsVsCodeRunning,
            TryLaunchVsCode,
            DefaultHandshakeDirectory(),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(25))
    {
        CanOpen = FindExecutable() is not null;
        HasExtension = IsExtensionInstalled();
    }

    internal VsCodeBridge(
        Func<bool> isRunning,
        string handshakeDirectory,
        TimeSpan timeout)
        : this(isRunning, (_, _) => true, handshakeDirectory, timeout, timeout)
    {
    }

    internal VsCodeBridge(
        Func<bool> isRunning,
        Func<string, bool> launcher,
        string handshakeDirectory,
        TimeSpan timeout)
        : this(isRunning, (directory, _) => launcher(directory), handshakeDirectory, timeout, timeout)
    {
    }

    internal VsCodeBridge(
        Func<bool> isRunning,
        Func<string, bool, bool> launcher,
        string handshakeDirectory,
        TimeSpan timeout,
        TimeSpan launchTimeout)
    {
        _isRunning = isRunning;
        _launcher = launcher;
        _handshakeDirectory = handshakeDirectory;
        _timeout = timeout;
        _launchTimeout = launchTimeout;
    }

    public bool IsRunning => _isRunning();

    /// <summary>Whether VS Code is installed where Noah can start it.</summary>
    public bool CanOpen { get; internal init; } = true;

    /// <summary>Whether the companion extension is installed, so silence means no window is open.</summary>
    public bool HasExtension { get; internal init; } = true;

    internal string HandshakeDirectory => _handshakeDirectory;

    public async Task<VsCodeConnectionResult> ConnectAsync(CancellationToken ct, string? workingDirectory = null)
    {
        if (!_isRunning())
            return new(VsCodeConnectionState.NotRunning, "VS Code is not running; editor review will use manual fallback.");

        return await WaitForHandshakeAsync(_timeout, workingDirectory, ct).ConfigureAwait(false);
    }

    /// <param name="trustWorkspace">Skips VS Code's own question about trusting the folder.</param>
    public async Task<VsCodeConnectionResult> LaunchAndConnectAsync(
        string workingDirectory,
        CancellationToken ct,
        bool trustWorkspace = true)
    {
        if (!_launcher(workingDirectory, trustWorkspace))
            return new(VsCodeConnectionState.NotRunning, "Failed to launch VS Code; editor review will use manual fallback.");

        var processDeadline = DateTime.UtcNow + _launchTimeout;
        while (DateTime.UtcNow < processDeadline && !_isRunning())
        {
            await Task.Delay(10, ct).ConfigureAwait(false);
        }

        if (!_isRunning())
            return new(VsCodeConnectionState.NotRunning, "VS Code process was not detected after launch; editor review will use manual fallback.");

        // Windows that were already open answer first, so keep asking until the new one does.
        var deadline = DateTime.UtcNow + _launchTimeout;
        while (true)
        {
            var result = await WaitForHandshakeAsync(_launchTimeout, workingDirectory, ct).ConfigureAwait(false);
            if (result.ProjectOpen != false || DateTime.UtcNow >= deadline) return result;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<VsCodeChangeSignal> PollChangeSignals(string workingDirectory)
    {
        if (!Directory.Exists(_handshakeDirectory))
            return Array.Empty<VsCodeChangeSignal>();

        string[] files;
        try
        {
            files = Directory.GetFiles(_handshakeDirectory, "signal-*.json");
            Array.Sort(files, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<VsCodeChangeSignal>();
        }

        if (files.Length == 0)
            return Array.Empty<VsCodeChangeSignal>();

        var matched = new List<VsCodeChangeSignal>();
        var normalizedWorkingDir = NormalizePath(workingDirectory);

        foreach (var file in files)
        {
            try
            {
                var content = File.ReadAllText(file);
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;

                string? ws = root.TryGetProperty("workspace", out var wsProp) && wsProp.ValueKind == JsonValueKind.String
                    ? wsProp.GetString()
                    : null;

                if (ws is null || NormalizePath(ws).Equals(normalizedWorkingDir, StringComparison.OrdinalIgnoreCase))
                {
                    string? activeFile = root.TryGetProperty("activeFile", out var fProp) && fProp.ValueKind == JsonValueKind.String
                        ? fProp.GetString()
                        : null;
                    string? timestamp = root.TryGetProperty("timestamp", out var tProp) && tProp.ValueKind == JsonValueKind.String
                        ? tProp.GetString()
                        : null;

                    matched.Add(new VsCodeChangeSignal(ws, activeFile, timestamp));
                    try { File.Delete(file); } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                try { File.Delete(file); } catch { }
            }
        }

        return matched;
    }

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private async Task<VsCodeConnectionResult> WaitForHandshakeAsync(TimeSpan timeout, string? workingDirectory, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_handshakeDirectory);
        var request = Path.Combine(_handshakeDirectory, $"{token}.request");
        var acknowledgement = Path.Combine(_handshakeDirectory, $"{token}.connected");
        var projectOpen = Path.Combine(_handshakeDirectory, $"{token}.open");
        try
        {
            // Moved into place so the extension never reads half of it.
            var partial = request + ".partial";
            await File.WriteAllTextAsync(partial, NoahJson.Serialize(new { workspace = workingDirectory }), ct).ConfigureAwait(false);
            File.Move(partial, request);

            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(acknowledgement))
                    return new(VsCodeConnectionState.Connected, "VS Code connected; editor review is available.",
                        workingDirectory is null ? null : await IsProjectOpenAsync(acknowledgement, projectOpen, ct).ConfigureAwait(false));
                await Task.Delay(50, ct).ConfigureAwait(false);
            }

            return Unavailable();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Unavailable();
        }
        finally
        {
            try { File.Delete(request); } catch { }
            try { File.Delete(acknowledgement); } catch { }
            try { File.Delete(projectOpen); } catch { }
        }
    }

    /// <summary>Every window answers, and the one with the project open may not be the first.</summary>
    private static async Task<bool?> IsProjectOpenAsync(string acknowledgement, string projectOpen, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + OtherWindowsWait;
        while (!File.Exists(projectOpen))
        {
            if (DateTime.UtcNow >= deadline)
                return (await File.ReadAllTextAsync(acknowledgement, ct).ConfigureAwait(false)).Contains("workspace", StringComparison.Ordinal)
                    ? false : null;
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
        return true;
    }

    private static VsCodeConnectionResult Unavailable() => new(
        VsCodeConnectionState.ExtensionUnavailable,
        "VS Code is running, but the Noah Review extension did not respond; editor review will use manual fallback.");

    internal static string DefaultHandshakeDirectory()
    {
        var primary = Path.Combine(Path.GetTempPath(), "noah-vscode-bridge");
        var legacy = Path.Combine(Path.GetTempPath(), "irl-vscode-bridge");
        if (!Directory.Exists(primary) && Directory.Exists(legacy)) return legacy;
        return primary;
    }

    private static string ConfiguredExecutable()
    {
        var executable = Environment.GetEnvironmentVariable("NOAH_VSCODE")
            ?? Environment.GetEnvironmentVariable("IRL_VSCODE");
        return string.IsNullOrWhiteSpace(executable) ? "code" : executable;
    }

    /// <summary>The command that starts VS Code, or null when it is not installed.</summary>
    private static string? FindExecutable()
    {
        var executable = ConfiguredExecutable();
        if (Path.IsPathRooted(executable)) return File.Exists(executable) ? executable : null;

        string[] extensions = OperatingSystem.IsWindows() ? [".cmd", ".exe", ""] : [""];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (extensions.Any(extension => File.Exists(Path.Combine(folder, executable + extension))))
                return executable;

        // On a Mac the command is only on the PATH if it was added by hand.
        const string macCommand = "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code";
        return OperatingSystem.IsMacOS() && File.Exists(macCommand) ? macCommand : null;
    }

    private static bool IsExtensionInstalled()
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vscode", "extensions");
            return Directory.Exists(folder)
                && Directory.EnumerateDirectories(folder, "noah-harness.noah-vscode-review-*").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryLaunchVsCode(string workingDirectory, bool trustWorkspace)
    {
        var executable = FindExecutable() ?? ConfiguredExecutable();

        try
        {
            var startInfo = BuildLaunchStartInfo(executable, workingDirectory, trustWorkspace);

            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch
        {
            return false;
        }
    }

    internal static ProcessStartInfo BuildLaunchStartInfo(string executable, string workingDirectory, bool trustWorkspace = true)
    {
        if (OperatingSystem.IsWindows() && string.Equals(executable, "code", StringComparison.OrdinalIgnoreCase))
        {
            return new ProcessStartInfo
            {
                FileName = executable,
                Arguments = (trustWorkspace ? "--disable-workspace-trust " : string.Empty) + $"\"{workingDirectory}\"",
                UseShellExecute = true,
            };
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (trustWorkspace) startInfo.ArgumentList.Add("--disable-workspace-trust");
        startInfo.ArgumentList.Add(workingDirectory);
        return startInfo;
    }

    private static bool IsVsCodeRunning()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TERM_PROGRAM"), "vscode", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VSCODE_IPC_HOOK_CLI")))
            return true;

        var executable = Environment.GetEnvironmentVariable("NOAH_VSCODE")
            ?? Environment.GetEnvironmentVariable("IRL_VSCODE")
            ?? "code";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "code", "Code", "code-insiders", "codium", "code-oss",
            Path.GetFileNameWithoutExtension(executable),
        };

        try
        {
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (names.Contains(process.ProcessName)) return true;
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }

        return false;
    }
}

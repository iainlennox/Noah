using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Json;

namespace Noah.Extensions.BusinessCentral;

internal sealed record AlMcpToolResponse(bool IsError, string Content);

/// <summary>Runs one AL MCP tool call against a project-scoped server process.</summary>
internal static class AlMcpClient
{
    public static async Task<AlMcpToolResponse> CallAsync(
        string project,
        string? configuredAlTool,
        int timeoutMs,
        string toolName,
        JsonObject toolArguments,
        CancellationToken ct)
    {
        var alTool = ResolveAlTool(configuredAlTool);
        var start = new ProcessStartInfo
        {
            FileName = alTool.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : alTool,
            WorkingDirectory = project,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (alTool.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(alTool);
        start.ArgumentList.Add("launchmcpserver");
        start.ArgumentList.Add("--transport");
        start.ArgumentList.Add("stdio");
        start.ArgumentList.Add("--nolog");
        start.ArgumentList.Add(project);

        using var process = new Process { StartInfo = start };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data)) stderr.AppendLine(eventArgs.Data);
        };
        process.Start();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            await SendAsync(process, 1, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "irl-harness", ["version"] = "1.0" },
            }, timeout.Token).ConfigureAwait(false);
            await ReadResultAsync(process, 1, stderr, timeout.Token).ConfigureAwait(false);
            await SendAsync(process, null, "notifications/initialized", new JsonObject(), timeout.Token).ConfigureAwait(false);

            await SendAsync(process, 2, "tools/call", new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = toolArguments,
            }, timeout.Token).ConfigureAwait(false);
            var result = await ReadResultAsync(process, 2, stderr, timeout.Token).ConfigureAwait(false);
            var isError = result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
            return new AlMcpToolResponse(isError, ExtractContent(result));
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    private static async Task SendAsync(
        Process process,
        int? id,
        string method,
        JsonObject parameters,
        CancellationToken ct)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        };
        if (id is not null) message["id"] = id.Value;
        await process.StandardInput.WriteLineAsync(message.ToJsonString(NoahJson.Options).AsMemory(), ct).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadResultAsync(
        Process process,
        int expectedId,
        StringBuilder stderr,
        CancellationToken ct)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                throw new InvalidOperationException(
                    $"AL MCP server stopped before responding: {Truncate(stderr.ToString().Trim(), 1_000)}");
            if (!TryParse(line, out var message)) continue;
            if (!message.TryGetProperty("id", out var id) || !id.TryGetInt32(out var responseId) || responseId != expectedId)
                continue;
            if (message.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"AL MCP error: {Truncate(error.GetRawText(), 1_000)}");
            if (!message.TryGetProperty("result", out var result))
                throw new InvalidOperationException("AL MCP response contained no result.");
            return result.Clone();
        }
    }

    private static bool TryParse(string line, out JsonElement message)
    {
        message = default;
        try
        {
            using var document = JsonDocument.Parse(line);
            message = document.RootElement.Clone();
            return message.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ExtractContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return result.GetRawText();
        var text = content.EnumerateArray()
            .Where(item => item.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
            .Select(item => item.GetProperty("text").GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value));
        var combined = string.Join(Environment.NewLine, text!);
        return string.IsNullOrWhiteSpace(combined) ? result.GetRawText() : combined;
    }

    internal static string ResolveAlTool(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        var fromEnvironment = Environment.GetEnvironmentVariable("AL_TOOL_PATH");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return Path.GetFullPath(fromEnvironment);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var extensionRoots = new[]
        {
            Path.Combine(profile, ".vscode", "extensions"),
            Path.Combine(profile, ".vscode-oss", "extensions"),
            Path.Combine(profile, ".vscode-server", "extensions"),
        };
        foreach (var root in extensionRoots)
        {
            if (!Directory.Exists(root)) continue;
            var found = Directory.EnumerateDirectories(root, "ms-dynamics-smb.al-*")
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .SelectMany(path => new[]
                {
                    Path.Combine(path, "bin", "altool.dll"),
                    Path.Combine(path, "bin", OperatingSystem.IsWindows() ? "altool.exe" : "altool"),
                })
                .FirstOrDefault(File.Exists);
            if (found is not null) return found;
        }

        return OperatingSystem.IsWindows() ? "altool.exe" : "altool";
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "...";
}

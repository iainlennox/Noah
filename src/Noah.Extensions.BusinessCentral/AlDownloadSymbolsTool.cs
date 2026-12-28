using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Downloads AL dependency symbols through Microsoft's AL MCP server.</summary>
public sealed class AlDownloadSymbolsTool : ITool
{
    private readonly IAlSymbolDownloader _downloader;

    public AlDownloadSymbolsTool() : this(new AlMcpSymbolDownloader())
    {
    }

    internal AlDownloadSymbolsTool(IAlSymbolDownloader downloader)
    {
        _downloader = downloader;
    }

    public ToolSchema Schema { get; } = new(
        "al_downloadsymbols",
        "Downloads Business Central dependency symbols into .alpackages using the installed AL MCP server.",
        AlToolSupport.Schema("Download symbols required to compile an AL project.",
            """
            {"project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "globalSourcesOnly":{"type":"boolean","description":"Use Microsoft NuGet feeds and AppSource without a Business Central sign-in. Defaults to false."},
             "force":{"type":"boolean","description":"Redownload symbols even when cached. Defaults to false."},
             "noCache":{"type":"boolean","description":"Ignore cached authentication and require a fresh sign-in. Defaults to false."},
             "alToolPath":{"type":"string","description":"Path to altool/altool.exe/altool.dll. Auto-detected when omitted."},
             "timeoutMs":{"type":"integer","description":"Timeout in milliseconds. Defaults to 300000."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var cache = Path.Combine(project, ".alpackages");
            Directory.CreateDirectory(cache);
            var before = SymbolPackages(cache);
            var request = new AlSymbolDownloadRequest(
                project,
                Bool(arguments, "globalSourcesOnly"),
                Bool(arguments, "force"),
                Bool(arguments, "noCache"),
                AlToolSupport.String(arguments, "alToolPath"),
                Math.Clamp(AlToolSupport.Int(arguments, "timeoutMs", 300_000), 1_000, 1_800_000));

            var response = await _downloader.DownloadAsync(request, ct).ConfigureAwait(false);
            var after = SymbolPackages(cache);
            if (response.IsError)
                return ToolResult.Fail($"AL symbol download failed: {response.Content}");

            return ToolResult.Ok(new
            {
                project,
                packageCachePath = cache,
                request.GlobalSourcesOnly,
                downloaded = after.Except(before, StringComparer.OrdinalIgnoreCase).ToArray(),
                symbolPackages = after,
                response = response.Content,
                nextStep = "Run al_build to verify the project against the downloaded symbols.",
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail("AL symbol download timed out.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or JsonException or Win32Exception)
        {
            return ToolResult.Fail($"Could not download AL symbols: {ex.Message}");
        }
    }

    private static bool Bool(JsonElement arguments, string name)
        => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string[] SymbolPackages(string cache)
        => Directory.EnumerateFiles(cache, "*.app")
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

internal sealed record AlSymbolDownloadRequest(
    string Project,
    bool GlobalSourcesOnly,
    bool Force,
    bool NoCache,
    string? AlToolPath,
    int TimeoutMs);

internal sealed record AlSymbolDownloadResponse(bool IsError, string Content);

internal interface IAlSymbolDownloader
{
    Task<AlSymbolDownloadResponse> DownloadAsync(AlSymbolDownloadRequest request, CancellationToken ct);
}

/// <summary>One-shot stdio MCP client for the AL development tools.</summary>
internal sealed class AlMcpSymbolDownloader : IAlSymbolDownloader
{
    public async Task<AlSymbolDownloadResponse> DownloadAsync(AlSymbolDownloadRequest request, CancellationToken ct)
    {
        var response = await AlMcpClient.CallAsync(
            request.Project,
            request.AlToolPath,
            request.TimeoutMs,
            "al_downloadsymbols",
            new JsonObject
            {
                ["projectPath"] = request.Project,
                ["globalSourcesOnly"] = request.GlobalSourcesOnly,
                ["force"] = request.Force,
                ["noCache"] = request.NoCache,
            },
            ct).ConfigureAwait(false);
        return new AlSymbolDownloadResponse(response.IsError, response.Content);
    }
}

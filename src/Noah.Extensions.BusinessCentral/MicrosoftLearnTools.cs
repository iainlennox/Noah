using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Searches Microsoft's public Learn MCP service and records the response as evidence.</summary>
public sealed class MicrosoftLearnSearchTool : ITool
{
    private readonly MicrosoftLearnMcpClient _client;
    private readonly VerificationEvidenceStore _evidence;

    public MicrosoftLearnSearchTool() : this(new MicrosoftLearnMcpClient(), new VerificationEvidenceStore())
    {
    }

    internal MicrosoftLearnSearchTool(MicrosoftLearnMcpClient client, VerificationEvidenceStore evidence)
    {
        _client = client;
        _evidence = evidence;
    }

    public ToolSchema Schema { get; } = new(
        "microsoft_docs_search",
        "Searches current official Microsoft Learn documentation. Use before writing or changing version-sensitive Business Central AL code.",
        AlToolSupport.Schema("Search official Microsoft Learn documentation.",
            """
            {"query":{"type":"string","description":"A focused documentation question including Business Central, AL, and the relevant API or construct."}}
            """, "query"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var query = AlToolSupport.String(arguments, "query");
        if (string.IsNullOrWhiteSpace(query)) return ToolResult.Fail("The 'query' argument is required.");

        try
        {
            var content = await _client.CallAsync("microsoft_docs_search", "query", query, ct).ConfigureAwait(false);
            var record = await _evidence.RecordAsync(
                context.WorkingDirectory, "search", query, null, content, ct).ConfigureAwait(false);
            return ToolResult.Ok(new
            {
                evidenceId = record.Id,
                source = "Microsoft Learn",
                query,
                content,
                note = "Search results locate candidate sources. Fetch the relevant page before citing it in an AL verification audit.",
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail("Microsoft Learn search timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or IOException
            or UnauthorizedAccessException or ArgumentException)
        {
            return ToolResult.Fail($"Microsoft Learn search failed: {ex.Message}");
        }
    }
}

/// <summary>Fetches an official Microsoft Learn page and records a host-verifiable citation.</summary>
public sealed class MicrosoftLearnFetchTool : ITool
{
    private readonly MicrosoftLearnMcpClient _client;
    private readonly VerificationEvidenceStore _evidence;

    public MicrosoftLearnFetchTool() : this(new MicrosoftLearnMcpClient(), new VerificationEvidenceStore())
    {
    }

    internal MicrosoftLearnFetchTool(MicrosoftLearnMcpClient client, VerificationEvidenceStore evidence)
    {
        _client = client;
        _evidence = evidence;
    }

    public ToolSchema Schema { get; } = new(
        "microsoft_docs_fetch",
        "Fetches an official Microsoft Learn page and creates evidence that can be referenced by al_audit.",
        AlToolSupport.Schema("Fetch an official Microsoft Learn documentation page.",
            """
            {"url":{"type":"string","description":"An https://learn.microsoft.com documentation URL returned by microsoft_docs_search."}}
            """, "url"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var url = AlToolSupport.String(arguments, "url");
        if (!TryOfficialLearnUrl(url, out var normalized))
            return ToolResult.Fail("The 'url' argument must be an HTTPS URL hosted at learn.microsoft.com.");

        try
        {
            var content = await _client.CallAsync("microsoft_docs_fetch", "url", normalized, ct).ConfigureAwait(false);
            var record = await _evidence.RecordAsync(
                context.WorkingDirectory, "fetch", normalized, normalized, content, ct).ConfigureAwait(false);
            return ToolResult.Ok(new
            {
                evidenceId = record.Id,
                source = "Microsoft Learn",
                url = normalized,
                retrievedAtUtc = record.RetrievedAtUtc,
                contentHash = record.ContentHash,
                content,
                note = "Reference this evidenceId in al_audit together with an exact supporting quotation copied from content. The audit verifies the quotation verbatim against this host-recorded document.",
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail("Microsoft Learn fetch timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or IOException
            or UnauthorizedAccessException or ArgumentException)
        {
            return ToolResult.Fail($"Microsoft Learn fetch failed: {ex.Message}");
        }
    }

    internal static bool TryOfficialLearnUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("learn.microsoft.com", StringComparison.OrdinalIgnoreCase))
            return false;
        normalized = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
        return true;
    }
}

/// <summary>
/// Minimal Streamable HTTP MCP client for Microsoft Learn. Remote tool schemas are
/// discovered for every session instead of being assumed to be stable.
/// </summary>
internal sealed class MicrosoftLearnMcpClient
{
    private static readonly Uri DefaultEndpoint = new("https://learn.microsoft.com/api/mcp?maxTokenBudget=6000");
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, RemoteTool>? _tools;
    private string? _sessionId;
    private int _requestId;

    public MicrosoftLearnMcpClient(HttpClient? http = null, Uri? endpoint = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _endpoint = endpoint ?? DefaultEndpoint;
    }

    public async Task<string> CallAsync(
        string toolName,
        string preferredArgument,
        string value,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(ct).ConfigureAwait(false);
            if (!_tools!.TryGetValue(toolName, out var tool))
                throw new InvalidOperationException($"Microsoft Learn does not currently advertise the '{toolName}' tool.");

            var argumentName = ResolveArgument(tool, preferredArgument);
            var parameters = new JsonObject
            {
                ["name"] = tool.Name,
                ["arguments"] = new JsonObject { [argumentName] = value },
            };

            JsonElement response;
            try
            {
                response = await RequestAsync("tools/call", parameters, expectResponse: true, ct).ConfigureAwait(false);
            }
            catch (McpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                ResetSession();
                await EnsureInitializedAsync(ct).ConfigureAwait(false);
                if (!_tools!.TryGetValue(toolName, out tool))
                    throw new InvalidOperationException($"Microsoft Learn no longer advertises the '{toolName}' tool.", ex);
                argumentName = ResolveArgument(tool, preferredArgument);
                parameters["name"] = tool.Name;
                parameters["arguments"] = new JsonObject { [argumentName] = value };
                response = await RequestAsync("tools/call", parameters, expectResponse: true, ct).ConfigureAwait(false);
            }

            if (response.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
                throw new InvalidOperationException(ExtractContent(response));
            return ExtractContent(response);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_tools is not null) return;

        var initialize = new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "noah", ["version"] = "1.0" },
        };
        await RequestAsync("initialize", initialize, expectResponse: true, ct).ConfigureAwait(false);
        await RequestAsync("notifications/initialized", new JsonObject(), expectResponse: false, ct).ConfigureAwait(false);
        var listed = await RequestAsync("tools/list", new JsonObject(), expectResponse: true, ct).ConfigureAwait(false);
        if (!listed.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Microsoft Learn returned no MCP tool list.");

        _tools = tools.EnumerateArray()
            .Where(x => x.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            .Select(x => new RemoteTool(
                x.GetProperty("name").GetString()!,
                x.TryGetProperty("inputSchema", out var schema) ? schema.Clone() : default))
            .ToDictionary(x => x.Name, StringComparer.Ordinal);
    }

    private async Task<JsonElement> RequestAsync(
        string method,
        JsonObject parameters,
        bool expectResponse,
        CancellationToken ct)
    {
        var id = expectResponse ? Interlocked.Increment(ref _requestId) : (int?)null;
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        };
        if (id is not null) envelope["id"] = id.Value;

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(_sessionId))
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        request.Content = new StringContent(envelope.ToJsonString(NoahJson.Options), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
            _sessionId = sessions.FirstOrDefault() ?? _sessionId;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new McpRequestException(response.StatusCode, $"MCP request '{method}' failed with HTTP {(int)response.StatusCode}: {Truncate(body, 800)}");
        if (!expectResponse) return default;

        var json = ParseMcpBody(body, response.Content.Headers.ContentType?.MediaType);
        if (json.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"Microsoft Learn MCP error: {Truncate(error.GetRawText(), 800)}");
        if (!json.TryGetProperty("result", out var result))
            throw new InvalidOperationException($"Microsoft Learn MCP response to '{method}' contained no result.");
        return result.Clone();
    }

    private static JsonElement ParseMcpBody(string body, string? mediaType)
    {
        if (mediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true
            || body.TrimStart().StartsWith("event:", StringComparison.Ordinal)
            || body.TrimStart().StartsWith("data:", StringComparison.Ordinal))
        {
            foreach (var line in body.Split('\n').Reverse())
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = trimmed[5..].Trim();
                if (data.Length == 0) continue;
                using var eventDocument = JsonDocument.Parse(data);
                return eventDocument.RootElement.Clone();
            }
            throw new JsonException("The MCP event stream contained no JSON data event.");
        }

        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string ResolveArgument(RemoteTool tool, string preferred)
    {
        if (tool.InputSchema.ValueKind == JsonValueKind.Object
            && tool.InputSchema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            if (properties.TryGetProperty(preferred, out _)) return preferred;
            var required = tool.InputSchema.TryGetProperty("required", out var requiredElement)
                && requiredElement.ValueKind == JsonValueKind.Array
                ? requiredElement.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
                : null;
            if (required is not null && properties.TryGetProperty(required, out _)) return required;
        }
        throw new InvalidOperationException($"The discovered schema for '{tool.Name}' has no supported string argument.");
    }

    private static string ExtractContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return result.GetRawText();
        var parts = content.EnumerateArray()
            .Where(x => x.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            .Select(x => x.GetProperty("text").GetString())
            .Where(x => !string.IsNullOrWhiteSpace(x));
        var combined = string.Join(Environment.NewLine, parts!);
        return string.IsNullOrWhiteSpace(combined) ? result.GetRawText() : combined;
    }

    private void ResetSession()
    {
        _tools = null;
        _sessionId = null;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "...";

    private sealed record RemoteTool(string Name, JsonElement InputSchema);

    private sealed class McpRequestException(HttpStatusCode statusCode, string message)
        : HttpRequestException(message, null, statusCode);
}

internal sealed class VerificationEvidenceStore
{
    internal const string EvidenceDirectory = ".noah/evidence";
    internal const string LegacyEvidenceDirectory = ".irl/evidence";

    internal static string ResolveEvidenceDirectory(string workingDirectory)
    {
        var primary = Path.Combine(workingDirectory, EvidenceDirectory);
        if (Directory.Exists(primary)) return primary;
        var legacy = Path.Combine(workingDirectory, LegacyEvidenceDirectory);
        if (Directory.Exists(legacy)) return legacy;
        return primary;
    }
    internal const string BuildReceiptName = "latest-al-build.json";
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DocumentationEvidence> _documentation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BuildReceipt> _builds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ValidationReceipt>> _validations = new(StringComparer.Ordinal);

    public async Task<DocumentationEvidence> RecordAsync(
        string workingDirectory,
        string kind,
        string request,
        string? url,
        string content,
        CancellationToken ct)
    {
        var hash = Hash(content);
        var record = new DocumentationEvidence(
            $"mslearn-{Guid.NewGuid():N}",
            kind,
            request,
            url,
            DateTimeOffset.UtcNow,
            hash,
            ExtractTitle(content),
            Excerpt(content),
            content);
        var directory = ResolveEvidenceDirectory(workingDirectory);
        var path = Path.Combine(directory, record.Id + ".json");
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, NoahJson.Serialize(record) + Environment.NewLine, new UTF8Encoding(false), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
        _documentation[record.Id] = record;
        return record;
    }

    public IReadOnlyDictionary<string, DocumentationEvidence> DocumentationSnapshot()
        => new Dictionary<string, DocumentationEvidence>(_documentation, StringComparer.Ordinal);

    public void Clear()
    {
        _documentation.Clear();
        _builds.Clear();
        _validations.Clear();
    }

    public async Task RecordBuildAsync(string project, BuildReceipt receipt, CancellationToken ct)
    {
        _builds[Path.GetFullPath(project)] = receipt;
        var directory = ResolveEvidenceDirectory(project);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, BuildReceiptName),
            NoahJson.Serialize(receipt) + Environment.NewLine,
            new UTF8Encoding(false),
            ct).ConfigureAwait(false);
    }

    public BuildReceipt? GetBuildReceipt(string project)
        => _builds.TryGetValue(Path.GetFullPath(project), out var receipt) ? receipt : null;

    public async Task RecordValidationAsync(string project, ValidationReceipt receipt, CancellationToken ct)
    {
        var fullProject = Path.GetFullPath(project);
        var receipts = _validations.GetOrAdd(
            fullProject, _ => new ConcurrentDictionary<string, ValidationReceipt>(StringComparer.Ordinal));
        receipts[receipt.Id] = receipt;
        var directory = ResolveEvidenceDirectory(project);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, receipt.Id + ".json"),
            NoahJson.Serialize(receipt) + Environment.NewLine,
            new UTF8Encoding(false),
            ct).ConfigureAwait(false);
    }

    public IReadOnlyList<ValidationReceipt> GetValidationReceipts(string project)
        => _validations.TryGetValue(Path.GetFullPath(project), out var receipts)
            ? receipts.Values.OrderBy(x => x.CompletedAtUtc).ToList()
            : Array.Empty<ValidationReceipt>();

    public ValidationReceipt? GetValidationReceipt(string project, string id)
        => _validations.TryGetValue(Path.GetFullPath(project), out var receipts)
           && receipts.TryGetValue(id, out var receipt)
            ? receipt
            : null;

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string Hash(string content)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    public static string HashProjectInputs(string project)
    {
        var files = AlToolSupport.EnumerateFiles(project, "*.al", 20_000)
            .Concat(Directory.EnumerateFiles(project, "*.ruleset.json", SearchOption.TopDirectoryOnly))
            .Append(Path.Combine(project, "app.json"))
            .Where(File.Exists)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => Path.GetRelativePath(project, x), StringComparer.Ordinal)
            .ToList();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files)
        {
            var relative = Encoding.UTF8.GetBytes(Path.GetRelativePath(project, path).Replace(Path.DirectorySeparatorChar, '/'));
            hash.AppendData(relative);
            hash.AppendData([0]);
            using var stream = File.OpenRead(path);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
            hash.AppendData([0]);
        }
        return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string? ExtractTitle(string content)
    {
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal)) return trimmed[2..].Trim();
        }
        return null;
    }

    private static string Excerpt(string content)
    {
        var normalized = string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 1200 ? normalized : normalized[..1200] + "...";
    }
}

internal sealed record DocumentationEvidence(
    string Id,
    string Kind,
    string Request,
    string? Url,
    DateTimeOffset RetrievedAtUtc,
    string ContentHash,
    string? Title,
    string Excerpt,
    string Content);

internal sealed record BuildReceipt(
    DateTimeOffset CompletedAtUtc,
    string Project,
    string Compiler,
    string Output,
    int? ExitCode,
    bool Succeeded,
    string StandardOutput,
    string StandardError,
    string? ArtifactHash,
    string SourceHash);

internal sealed record ValidationReceipt(
    string Id,
    DateTimeOffset CompletedAtUtc,
    string Project,
    string Kind,
    string Description,
    string? Command,
    int? ExitCode,
    bool Succeeded,
    string StandardOutput,
    string StandardError,
    string SourceHash)
{
    public bool SourceBindingVerified { get; init; } = true;
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

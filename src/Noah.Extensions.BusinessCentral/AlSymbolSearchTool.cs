using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Tools;

namespace Noah.Extensions.BusinessCentral;

/// <summary>Searches project and dependency symbols through Microsoft's AL language server.</summary>
public sealed class AlSymbolSearchTool : ITool
{
    private const int MaxResults = 20;
    private const int MaxUnsuccessfulSearchesPerPurpose = 3;
    private readonly IAlSymbolSearcher _searcher;
    private readonly object _searchStateLock = new();
    private readonly Dictionary<string, SearchPurposeState> _searches = new(StringComparer.Ordinal);

    public AlSymbolSearchTool() : this(new AlMcpSymbolSearcher())
    {
    }

    internal AlSymbolSearchTool(IAlSymbolSearcher searcher)
    {
        _searcher = searcher;
    }

    public ToolSchema Schema { get; } = new(
        "al_symbolsearch",
        "Searches AL objects and members in the current project and downloaded dependency symbols using the AL language server.",
        AlToolSupport.Schema("Search AL symbols without extracting package contents into the project.",
            """
            {"purpose":{"type":"string","description":"Short stable description of the design question this search answers. Reuse it when refining a search so duplicate and unsuccessful attempts remain bounded."},
             "query":{"type":"string","description":"Name or partial name to find. Defaults to * only when objectName, kinds or memberKinds narrow the search."},
             "project":{"type":"string","description":"Project directory or app.json. Auto-detected when omitted."},
             "kinds":{"type":"array","items":{"type":"string"},"description":"Object kinds such as Table, Codeunit, Page, Report, Enum or Interface."},
             "objectName":{"type":"string","description":"Return members belonging to this object."},
             "memberKinds":{"type":"array","items":{"type":"string"},"description":"Member kinds such as Field, Method, Key, Action or Trigger."},
             "namespace":{"type":"string","description":"Restrict results to this namespace."},
             "access":{"type":"array","items":{"type":"string"},"description":"Accessibility values such as Public or Internal."},
             "obsoleteState":{"type":"array","items":{"type":"string"},"description":"Obsolete states such as No, Pending or Removed."},
             "match":{"type":"string","enum":["name","doc","all"],"description":"Search names, documentation, or both. Defaults to name."},
             "scope":{"type":"string","enum":["project","dependencies","all"],"description":"Search project source, downloaded dependencies, or both. Defaults to dependencies."},
             "limit":{"type":"integer","minimum":1,"maximum":20,"description":"Maximum results. Defaults to 20 and cannot exceed 20."},
             "alToolPath":{"type":"string","description":"Path to altool/altool.exe/altool.dll. Auto-detected when omitted."},
             "timeoutMs":{"type":"integer","description":"Timeout in milliseconds. Defaults to 120000."}}
            """, "purpose"));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            var purpose = AlToolSupport.String(arguments, "purpose")?.Trim();
            if (string.IsNullOrWhiteSpace(purpose))
                return ToolResult.Fail("The 'purpose' argument is required. Reuse a short stable purpose when refining the same design question.");

            var query = AlToolSupport.String(arguments, "query");
            var hasNarrowingFilter = arguments.TryGetProperty("objectName", out _)
                || arguments.TryGetProperty("kinds", out _)
                || arguments.TryGetProperty("memberKinds", out _);

            if (string.IsNullOrWhiteSpace(query))
            {
                if (hasNarrowingFilter)
                {
                    query = "*";
                }
                else
                {
                    return ToolResult.Fail("The 'query' argument is required when no object or member filters are specified.");
                }
            }
            if (IsBareWildcard(query) && !hasNarrowingFilter)
                return ToolResult.Fail(
                    "A wildcard symbol search requires objectName, kinds or memberKinds. Use a focused dependency query instead of enumerating all symbols.");

            var project = AlToolSupport.ResolveProject(context.WorkingDirectory, AlToolSupport.String(arguments, "project"));
            var filters = new JsonObject();
            AddArray(arguments, filters, "kinds");
            AddString(arguments, filters, "objectName");
            AddArray(arguments, filters, "memberKinds");
            AddString(arguments, filters, "namespace");
            AddArray(arguments, filters, "access");
            AddArray(arguments, filters, "obsoleteState");
            AddString(arguments, filters, "match");
            AddString(arguments, filters, "scope");
            filters["match"] ??= "name";
            filters["scope"] ??= "dependencies";
            filters["limit"] = Math.Clamp(AlToolSupport.Int(arguments, "limit", MaxResults), 1, MaxResults);

            var search = SearchKey.Create(purpose, query, filters);
            lock (_searchStateLock)
            {
                if (_searches.TryGetValue(search.Purpose, out var state))
                {
                    if (state.UnsuccessfulSearches >= MaxUnsuccessfulSearchesPerPurpose)
                        return ToolResult.Fail(
                            $"Three symbol searches for '{purpose}' returned no results. Stop searching, use a simpler verified design, ask the developer, or record the evidence gap.");
                    if (state.Searches.Any(previous => previous.IsEquivalentTo(search)))
                        return ToolResult.Fail(
                            $"An equivalent symbol search for '{purpose}' has already been performed. Use the existing result instead of repeating it.");
                }
            }

            var request = new AlSymbolSearchRequest(
                project,
                query,
                filters,
                AlToolSupport.String(arguments, "alToolPath"),
                Math.Clamp(AlToolSupport.Int(arguments, "timeoutMs", 120_000), 1_000, 1_800_000));
            var response = await _searcher.SearchAsync(request, ct).ConfigureAwait(false);
            if (response.IsError) return ToolResult.Fail($"AL symbol search failed: {response.Content}");

            try
            {
                using var document = JsonDocument.Parse(response.Content);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("symbols", out var symbolsArray) && symbolsArray.ValueKind == JsonValueKind.Array)
                {
                    var enriched = EnrichSymbols(project, symbolsArray);
                    RecordSearch(search, enriched.Count == 0);
                    var newRoot = new JsonObject();
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.NameEquals("symbols"))
                        {
                            newRoot["symbols"] = enriched;
                        }
                        else
                        {
                            newRoot[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                        }
                    }
                    newRoot["review"] = new JsonObject
                    {
                        ["purpose"] = purpose,
                        ["query"] = query,
                        ["scope"] = filters["scope"]!.GetValue<string>(),
                        ["match"] = filters["match"]!.GetValue<string>(),
                        ["resultCount"] = enriched.Count,
                        ["truncated"] = root.TryGetProperty("truncated", out var truncated)
                                        && truncated.ValueKind == JsonValueKind.True,
                    };
                    return ToolResult.Ok(newRoot);
                }

                return ToolResult.Ok(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                return ToolResult.Ok(new { project, query, response = response.Content });
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail("AL symbol search timed out.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or JsonException or Win32Exception)
        {
            return ToolResult.Fail($"Could not search AL symbols: {ex.Message}");
        }
    }

    private static void AddString(JsonElement source, JsonObject target, string name)
    {
        if (AlToolSupport.String(source, name) is { } value) target[name] = value;
    }

    private static void AddArray(JsonElement source, JsonObject target, string name)
    {
        if (!source.TryGetProperty(name, out var values) || values.ValueKind != JsonValueKind.Array) return;
        target[name] = new JsonArray(values.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => (JsonNode?)value.GetString())
            .ToArray());
    }

    private static bool IsBareWildcard(string query)
        => query.All(character => character is '*' or '?' or '"' or '\'' || char.IsWhiteSpace(character));

    private void RecordSearch(SearchKey search, bool unsuccessful)
    {
        lock (_searchStateLock)
        {
            if (!_searches.TryGetValue(search.Purpose, out var state))
            {
                state = new SearchPurposeState();
                _searches.Add(search.Purpose, state);
            }
            state.Searches.Add(search);
            if (unsuccessful) state.UnsuccessfulSearches++;
        }
    }

    private sealed class SearchPurposeState
    {
        public List<SearchKey> Searches { get; } = [];
        public int UnsuccessfulSearches { get; set; }
    }

    private sealed record SearchKey(string Purpose, string[] QueryTerms, string Filters)
    {
        public static SearchKey Create(string purpose, string query, JsonObject filters)
            => new(
                NormalizeText(purpose),
                Terms(query),
                filters.ToJsonString());

        public bool IsEquivalentTo(SearchKey other)
        {
            if (!string.Equals(Filters, other.Filters, StringComparison.Ordinal)
                || QueryTerms.Length != other.QueryTerms.Length)
                return false;
            for (var index = 0; index < QueryTerms.Length; index++)
            {
                var left = QueryTerms[index];
                var right = other.QueryTerms[index];
                if (left == right) continue;
                if (Math.Min(left.Length, right.Length) < 3
                    || (!left.StartsWith(right, StringComparison.Ordinal)
                        && !right.StartsWith(left, StringComparison.Ordinal)))
                    return false;
            }
            return true;
        }

        private static string NormalizeText(string value)
            => string.Join(' ', Terms(value));

        private static string[] Terms(string value)
            => value.ToLowerInvariant()
                .Split(value.Where(character => !char.IsLetterOrDigit(character)).Distinct().ToArray(),
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static JsonArray EnrichSymbols(string project, JsonElement symbolsArray)
    {
        var result = new JsonArray();
        foreach (var sym in symbolsArray.EnumerateArray())
        {
            if (sym.ValueKind != JsonValueKind.Object)
            {
                result.Add(JsonNode.Parse(sym.GetRawText()));
                continue;
            }

            var node = JsonNode.Parse(sym.GetRawText())!.AsObject();
            var kind = sym.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (string.Equals(kind, "Field", StringComparison.OrdinalIgnoreCase))
            {
                var container = sym.TryGetProperty("containerName", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var fieldName = sym.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (!string.IsNullOrWhiteSpace(container) && !string.IsNullOrWhiteSpace(fieldName))
                {
                    if (AlPackageSymbolReader.TryGetFieldMetadata(project, container, fieldName, out var fieldClass, out var calcFormula))
                    {
                        node["fieldClass"] = fieldClass;
                        if (!string.IsNullOrWhiteSpace(calcFormula))
                            node["calcFormula"] = calcFormula;
                    }
                }
            }
            result.Add(node);
        }
        return result;
    }
}

internal sealed record AlSymbolSearchRequest(
    string Project,
    string Query,
    JsonObject Filters,
    string? AlToolPath,
    int TimeoutMs);

internal sealed record AlSymbolSearchResponse(bool IsError, string Content);

internal interface IAlSymbolSearcher
{
    Task<AlSymbolSearchResponse> SearchAsync(AlSymbolSearchRequest request, CancellationToken ct);
}

internal sealed class AlMcpSymbolSearcher : IAlSymbolSearcher
{
    public async Task<AlSymbolSearchResponse> SearchAsync(AlSymbolSearchRequest request, CancellationToken ct)
    {
        var response = await AlMcpClient.CallAsync(
            request.Project,
            request.AlToolPath,
            request.TimeoutMs,
            "al_symbolsearch",
            new JsonObject
            {
                ["parameters"] = new JsonObject
                {
                    ["query"] = request.Query,
                    ["filters"] = request.Filters.DeepClone(),
                },
            },
            ct).ConfigureAwait(false);
        return new AlSymbolSearchResponse(response.IsError, response.Content);
    }
}

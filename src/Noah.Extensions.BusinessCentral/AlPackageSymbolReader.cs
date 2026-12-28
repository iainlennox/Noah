using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Noah.Extensions.BusinessCentral;

internal sealed record AlFieldMetadata(string FieldClass, string? CalcFormula);

/// <summary>Reads and caches table field metadata (FieldClass, CalcFormula) from AL packages and project sources.</summary>
internal static partial class AlPackageSymbolReader
{
    private static readonly ConcurrentDictionary<string, PackageCacheEntry> PackageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, LocalSourceCacheEntry> LocalSourceCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetFieldMetadata(
        string project,
        string tableName,
        string fieldName,
        out string? fieldClass,
        out string? calcFormula)
    {
        fieldClass = null;
        calcFormula = null;

        var cleanTable = NormalizeIdentifier(tableName);
        var cleanField = NormalizeIdentifier(fieldName);
        if (string.IsNullOrWhiteSpace(cleanTable) || string.IsNullOrWhiteSpace(cleanField))
            return false;

        // 1. Check dependency symbol packages (.alpackages/*.app)
        var packagesDir = Path.Combine(project, ".alpackages");
        if (Directory.Exists(packagesDir))
        {
            foreach (var appPath in Directory.EnumerateFiles(packagesDir, "*.app"))
            {
                var tables = GetOrLoadPackageTables(appPath);
                if (tables.TryGetValue(cleanTable, out var fields) && fields.TryGetValue(cleanField, out var meta))
                {
                    fieldClass = meta.FieldClass;
                    calcFormula = meta.CalcFormula;
                    return true;
                }
            }
        }

        // 2. Check local AL project source files
        var localTables = GetOrLoadLocalTables(project);
        if (localTables.TryGetValue(cleanTable, out var localFields) && localFields.TryGetValue(cleanField, out var localMeta))
        {
            fieldClass = localMeta.FieldClass;
            calcFormula = localMeta.CalcFormula;
            return true;
        }

        return false;
    }

    internal static void ClearCache()
    {
        PackageCache.Clear();
        LocalSourceCache.Clear();
    }

    private static IReadOnlyDictionary<string, Dictionary<string, AlFieldMetadata>> GetOrLoadPackageTables(string appPath)
    {
        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(appPath);
            if (PackageCache.TryGetValue(appPath, out var cached) && cached.LastWriteUtc == lastWrite)
                return cached.Tables;

            var tables = LoadPackageTables(appPath);
            if (tables.Count > 0)
                PackageCache[appPath] = new PackageCacheEntry(lastWrite, tables);
            return tables;
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, AlFieldMetadata>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static Dictionary<string, Dictionary<string, AlFieldMetadata>> LoadPackageTables(string appPath)
    {
        var result = new Dictionary<string, Dictionary<string, AlFieldMetadata>>(StringComparer.OrdinalIgnoreCase);
        using var rawStream = File.OpenRead(appPath);
        if (rawStream.Length < 4) return result;

        Span<byte> header = stackalloc byte[4];
        var read = rawStream.Read(header);
        rawStream.Seek(0, SeekOrigin.Begin);

        Stream stream = (read == 4 && header.SequenceEqual("NAVX"u8) && rawStream.Length >= 40)
            ? new OffsetStream(rawStream, 40)
            : rawStream;

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var entry = archive.Entries.FirstOrDefault(e => e.FullName.Equals("SymbolReference.json", StringComparison.OrdinalIgnoreCase));
        if (entry is null) return result;

        using var entryStream = entry.Open();
        using var doc = JsonDocument.Parse(entryStream);
        ExtractTablesRecursively(doc.RootElement, result);

        return result;
    }

    private static void ExtractTablesRecursively(
        JsonElement element,
        Dictionary<string, Dictionary<string, AlFieldMetadata>> tables)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("Tables", out var tablesArray) && tablesArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tableObj in tablesArray.EnumerateArray())
                    {
                        if (!tableObj.TryGetProperty("Name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
                            continue;

                        var tableName = NormalizeIdentifier(nameProp.GetString() ?? string.Empty);
                        if (string.IsNullOrWhiteSpace(tableName)) continue;

                        if (!tables.TryGetValue(tableName, out var fieldDict))
                        {
                            fieldDict = new Dictionary<string, AlFieldMetadata>(StringComparer.OrdinalIgnoreCase);
                            tables[tableName] = fieldDict;
                        }

                        if (!tableObj.TryGetProperty("Fields", out var fieldsArray) || fieldsArray.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var fieldObj in fieldsArray.EnumerateArray())
                        {
                            if (!fieldObj.TryGetProperty("Name", out var fNameProp) || fNameProp.ValueKind != JsonValueKind.String)
                                continue;

                            var fieldName = NormalizeIdentifier(fNameProp.GetString() ?? string.Empty);
                            if (string.IsNullOrWhiteSpace(fieldName)) continue;

                            string fieldClass = "Normal";
                            string? calcFormula = null;

                            if (fieldObj.TryGetProperty("Properties", out var propsArray) && propsArray.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var prop in propsArray.EnumerateArray())
                                {
                                    if (!prop.TryGetProperty("Name", out var pName) || pName.ValueKind != JsonValueKind.String)
                                        continue;

                                    var name = pName.GetString();
                                    if (string.Equals(name, "FieldClass", StringComparison.OrdinalIgnoreCase)
                                        && prop.TryGetProperty("Value", out var pVal) && pVal.ValueKind == JsonValueKind.String)
                                    {
                                        fieldClass = pVal.GetString() ?? "Normal";
                                    }
                                    else if (string.Equals(name, "CalcFormula", StringComparison.OrdinalIgnoreCase)
                                        && prop.TryGetProperty("Value", out var cfVal) && cfVal.ValueKind == JsonValueKind.String)
                                    {
                                        calcFormula = cfVal.GetString();
                                    }
                                }
                            }

                            fieldDict[fieldName] = new AlFieldMetadata(fieldClass, calcFormula);
                        }
                    }
                }

                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        ExtractTablesRecursively(prop.Value, tables);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        ExtractTablesRecursively(item, tables);
                }
                break;
        }
    }

    private static IReadOnlyDictionary<string, Dictionary<string, AlFieldMetadata>> GetOrLoadLocalTables(string project)
    {
        try
        {
            var files = AlToolSupport.EnumerateFiles(project, "*.al", 200).ToList();
            var latestWrite = files.Count > 0 ? files.Max(File.GetLastWriteTimeUtc) : DateTime.MinValue;

            if (LocalSourceCache.TryGetValue(project, out var cached) && cached.LastWriteUtc == latestWrite)
                return cached.Tables;

            var tables = new Dictionary<string, Dictionary<string, AlFieldMetadata>>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var content = File.ReadAllText(file);
                var tableMatch = TableHeaderRegex().Match(content);
                if (!tableMatch.Success) continue;

                var tableName = NormalizeIdentifier(tableMatch.Groups["name"].Value);
                if (string.IsNullOrWhiteSpace(tableName)) continue;

                if (!tables.TryGetValue(tableName, out var fieldDict))
                {
                    fieldDict = new Dictionary<string, AlFieldMetadata>(StringComparer.OrdinalIgnoreCase);
                    tables[tableName] = fieldDict;
                }

                foreach (Match fieldMatch in FieldDeclarationRegex().Matches(content))
                {
                    var fieldName = NormalizeIdentifier(fieldMatch.Groups["fname"].Value);
                    if (string.IsNullOrWhiteSpace(fieldName)) continue;

                    var scope = fieldMatch.Groups["scope"].Value;
                    string fieldClass = "Normal";
                    string? calcFormula = null;

                    var fcMatch = FieldClassRegex().Match(scope);
                    if (fcMatch.Success) fieldClass = fcMatch.Groups["fc"].Value;

                    var cfMatch = CalcFormulaRegex().Match(scope);
                    if (cfMatch.Success) calcFormula = cfMatch.Groups["cf"].Value.Trim();

                    fieldDict[fieldName] = new AlFieldMetadata(fieldClass, calcFormula);
                }
            }

            LocalSourceCache[project] = new LocalSourceCacheEntry(latestWrite, tables);
            return tables;
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, AlFieldMetadata>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string NormalizeIdentifier(string name)
        => name.Trim().Trim('"');

    [GeneratedRegex(@"\b(?:table|tableextension)\s+(?:\d+\s+)?(?:""(?<name>[^""]+)""|(?<name>\w+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableHeaderRegex();

    [GeneratedRegex(@"field\s*\(\s*\d+\s*;\s*(?:""(?<fname>[^""]+)""|(?<fname>\w+))\s*;(?<fbody>[^;{}]*(?:\{(?<scope>(?:[^{}]*|\{[^{}]*\})*)\})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FieldDeclarationRegex();

    [GeneratedRegex(@"\bFieldClass\s*=\s*(?<fc>FlowField|FlowFilter|Normal)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FieldClassRegex();

    [GeneratedRegex(@"\bCalcFormula\s*=\s*(?<cf>[^;]+);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CalcFormulaRegex();

    private sealed record PackageCacheEntry(DateTime LastWriteUtc, Dictionary<string, Dictionary<string, AlFieldMetadata>> Tables);
    private sealed record LocalSourceCacheEntry(DateTime LastWriteUtc, Dictionary<string, Dictionary<string, AlFieldMetadata>> Tables);

    private sealed class OffsetStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _offset;

        public OffsetStream(Stream inner, long offset)
        {
            _inner = inner;
            _offset = offset;
            _inner.Position = offset;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => Math.Max(0, _inner.Length - _offset);

        public override long Position
        {
            get => Math.Max(0, _inner.Position - _offset);
            set => _inner.Position = value + _offset;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override long Seek(long offset, SeekOrigin origin)
        {
            return origin switch
            {
                SeekOrigin.Begin => _inner.Seek(offset + _offset, SeekOrigin.Begin) - _offset,
                SeekOrigin.Current => _inner.Seek(offset, SeekOrigin.Current) - _offset,
                SeekOrigin.End => _inner.Seek(offset, SeekOrigin.End) - _offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

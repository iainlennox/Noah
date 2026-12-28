using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin;

/// <summary>Finds text in project files and returns the matching lines with their numbers.</summary>
public sealed class FsSearchTool : ITool
{
    private const int MaxMatches = 80;
    private const int MaxOutputLength = 8_000;
    private const int MaxLineLength = 200;
    private const long MaxFileSize = 2_000_000;

    public ToolSchema Schema { get; } = new(
        "fs_search",
        "Searches file contents with a regular expression. Returns matching lines with line numbers, to read with fs_read. Skips build output.",
        ToolSchemaBuilder.Schema(
            "Search files.",
            """
            {"pattern":{"type":"string","description":"Regular expression to find."},
             "path":{"type":"string","description":"File or folder to search. Defaults to the current working directory."},
             "files":{"type":"string","description":"Only search files matching this glob, e.g. *.cs"},
             "context":{"type":"integer","description":"Lines to show around each match. Defaults to 0."},
             "ignoreCase":{"type":"boolean","description":"Defaults to false."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        var pattern = ToolSchemaBuilder.GetOptional(arguments, "pattern");
        if (string.IsNullOrEmpty(pattern)) return ToolResult.Fail("The 'pattern' argument is required.");

        var root = Path.GetFullPath(ToolSchemaBuilder.GetOptional(arguments, "path") ?? ".", context.WorkingDirectory);
        if (!File.Exists(root) && !Directory.Exists(root)) return ToolResult.Fail($"File or folder not found: {root}");

        GlobPattern? filter = null;
        if (ToolSchemaBuilder.GetOptional(arguments, "files") is { Length: > 0 } files)
            filter = new GlobPattern(files.Contains('/') ? files : "**/" + files);

        var ignoreCase = arguments.TryGetProperty("ignoreCase", out var flag) && flag.ValueKind == JsonValueKind.True;
        var regex = CreateRegex(pattern, ignoreCase);
        var around = Math.Clamp(ToolSchemaBuilder.GetInt(arguments, "context", 0), 0, 10);

        var output = new StringBuilder();
        var matches = 0;
        var matchedFiles = 0;
        var stopped = false;
        try
        {
            foreach (var file in File.Exists(root) ? [root] : ProjectFiles.Enumerate(root))
            {
                ct.ThrowIfCancellationRequested();
                if (filter is not null && !File.Exists(root) && !filter.IsMatch(Path.GetRelativePath(root, file))) continue;
                if (await ReadLinesAsync(file, ct).ConfigureAwait(false) is not { } lines) continue;

                var shownUpTo = -1;
                for (var index = 0; index < lines.Length && !stopped; index++)
                {
                    if (!regex.IsMatch(lines[index])) continue;
                    if (matches == MaxMatches || output.Length > MaxOutputLength) { stopped = true; break; }
                    if (shownUpTo < 0)
                    {
                        matchedFiles++;
                        output.Append(output.Length > 0 ? "\n" : "").Append(ProjectFiles.Display(file, context.WorkingDirectory)).Append('\n');
                    }
                    matches++;
                    var from = Math.Max(shownUpTo + 1, index - around);
                    if (around > 0 && shownUpTo >= 0 && from > shownUpTo + 1) output.Append("--\n");
                    var to = Math.Min(lines.Length - 1, index + around);
                    for (var line = from; line <= to; line++)
                        output.Append(line + 1).Append(regex.IsMatch(lines[line]) ? ": " : "- ").Append(Short(lines[line])).Append('\n');
                    shownUpTo = Math.Max(shownUpTo, to);
                }
                if (stopped) break;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return ToolResult.Fail("The pattern took too long to match. Use a simpler one.");
        }

        if (stopped) output.Append("\n[Stopped early: there are more matches. Use a narrower pattern, path or files filter.]");
        var text = matches == 0 ? "No matches." : output.ToString().TrimEnd();
        return ToolResult.Ok(new { matches, files = matchedFiles, truncated = stopped, text }, text);
    }

    private static Regex CreateRegex(string pattern, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        var timeout = TimeSpan.FromSeconds(1);
        // Models often write alternatives the way grep does.
        pattern = pattern.Replace("\\|", "|", StringComparison.Ordinal);
        try { return new Regex(pattern, options, timeout); }
        catch (ArgumentException) { return new Regex(Regex.Escape(pattern), options, timeout); }
    }

    /// <summary>The file's lines, or null when it is binary, very large or unreadable.</summary>
    private static async Task<string[]?> ReadLinesAsync(string file, CancellationToken ct)
    {
        try
        {
            if (new FileInfo(file).Length > MaxFileSize) return null;
            var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            return text.AsSpan(0, Math.Min(text.Length, 4_096)).Contains('\0') ? null : text.ReplaceLineEndings("\n").Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Short(string line)
        => line.Length <= MaxLineLength ? line : line[..MaxLineLength] + "\u2026";
}

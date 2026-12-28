using System.Text;
using System.Text.Json;
using Noah.Sdk.Tools;

namespace Noah.Extensions.Builtin;

/// <summary>
/// Replaces exact text in an existing file, so a small change does not need the
/// whole file written out again. Keeps the file's line endings and byte order mark.
/// </summary>
public sealed class FsEditTool : ITool
{
    private const int MaxHintLines = 40;
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public ToolSchema Schema { get; } = new(
        "fs_edit",
        "Changes part of an existing file by replacing exact text. Prefer this to fs_write for any file that already exists.",
        ToolSchemaBuilder.Schema(
            "Replace text in a file. path, oldText and newText are required.",
            """
            {"path":{"type":"string","description":"Path to the existing file."},
             "oldText":{"type":"string","description":"The text to replace, copied exactly from the file including indentation. Include enough lines to match only one place, but no more."},
             "newText":{"type":"string","description":"The text to put in its place. Empty deletes oldText."},
             "replaceAll":{"type":"boolean","description":"Replace every match instead of requiring exactly one. Defaults to false."}}
            """));

    public async Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
    {
        if (!TryGetString(arguments, "path", out var path) || string.IsNullOrWhiteSpace(path))
            return ToolResult.Fail("The 'path' argument is required.");
        if (!TryGetString(arguments, "oldText", out var oldText) || oldText.Length == 0)
            return ToolResult.Fail("The 'oldText' argument is required. Use fs_write to create a file.");
        if (!TryGetString(arguments, "newText", out var newText))
            return ToolResult.Fail("The 'newText' argument is required. Pass an empty string to delete oldText.");
        var replaceAll = arguments.TryGetProperty("replaceAll", out var all) && all.ValueKind == JsonValueKind.True;

        try
        {
            var fullPath = Path.GetFullPath(path, context.WorkingDirectory);
            if (!File.Exists(fullPath))
                return ToolResult.Fail($"File not found: {fullPath}. Use fs_write to create it.");

            var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            var hasBom = bytes.AsSpan().StartsWith(Bom);
            var text = StrictUtf8.GetString(bytes, hasBom ? Bom.Length : 0, bytes.Length - (hasBom ? Bom.Length : 0));

            // Models send \n whatever the file uses. Only adapt when the text does not match as sent.
            if (!text.Contains(oldText, StringComparison.Ordinal) && text.Contains("\r\n", StringComparison.Ordinal))
                oldText = ToCrLf(oldText);
            if (UsesOnlyCrLf(text)) newText = ToCrLf(newText);

            var matches = FindAll(text, oldText);
            if (matches.Count == 0)
                return ToolResult.Fail(NotFoundMessage(text, oldText));
            if (matches.Count > 1 && !replaceAll)
                return ToolResult.Fail(
                    $"oldText matches {matches.Count} places (lines {string.Join(", ", matches.Take(10).Select(m => LineAt(text, m)))}). " +
                    "Nothing was changed. Include more surrounding lines, or set replaceAll to true.");
            if (oldText == newText)
                return ToolResult.Fail("oldText and newText are the same, so nothing was changed.");

            var edited = new StringBuilder(text.Length);
            var position = 0;
            foreach (var match in matches)
            {
                edited.Append(text, position, match - position).Append(newText);
                position = match + oldText.Length;
            }
            edited.Append(text, position, text.Length - position);

            var body = StrictUtf8.GetBytes(edited.ToString());
            await File.WriteAllBytesAsync(fullPath, hasBom ? [.. Bom, .. body] : body, ct).ConfigureAwait(false);
            return ToolResult.Ok(new { path = fullPath, replacements = matches.Count, line = LineAt(text, matches[0]) });
        }
        catch (OperationCanceledException)
        {
            return ToolResult.Fail("Cancelled.");
        }
        catch (DecoderFallbackException)
        {
            return ToolResult.Fail("The file is not UTF-8 text, so it was not changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ToolResult.Fail(ex.Message);
        }
    }

    private static bool TryGetString(JsonElement arguments, string property, out string value)
    {
        var found = arguments.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String;
        value = found ? element.GetString()! : string.Empty;
        return found;
    }

    private static string ToCrLf(string value)
        => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    private static bool UsesOnlyCrLf(string text)
        => text.Contains('\n') && !text.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n');

    private static List<int> FindAll(string text, string value)
    {
        var matches = new List<int>();
        for (var i = text.IndexOf(value, StringComparison.Ordinal);
             i >= 0;
             i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            matches.Add(i);
        return matches;
    }

    private static int LineAt(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    /// <summary>Shows the real text when only the spacing differs, so the next try can copy it.</summary>
    private static string NotFoundMessage(string text, string oldText)
    {
        const string message = "oldText was not found in the file. Nothing was changed. ";
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var wanted = oldText.Split('\n').Select(line => line.Trim()).ToList();
        while (wanted.Count > 0 && wanted[0].Length == 0) wanted.RemoveAt(0);
        while (wanted.Count > 0 && wanted[^1].Length == 0) wanted.RemoveAt(wanted.Count - 1);

        if (wanted.Count is > 0 and <= MaxHintLines)
            for (var start = 0; start + wanted.Count <= lines.Length; start++)
                if (wanted.Select((line, offset) => lines[start + offset].Trim() == line).All(same => same))
                    return message + $"Line {start + 1} differs only in spacing. Copy this exactly:\n"
                        + string.Join('\n', lines.Skip(start).Take(wanted.Count));

        return message + "Read the file again and copy the text exactly.";
    }
}

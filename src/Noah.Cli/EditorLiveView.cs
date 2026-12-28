using System.Text;
using System.Text.Json;
using Noah.Sdk.Agent;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;

namespace Noah.Cli;

/// <summary>
/// Tells the companion VS Code extension which file is being written and what has
/// arrived so far. The extension shows that in a read-only editor, then opens the
/// real file once the tool has saved it. Nothing here touches the project itself.
/// </summary>
internal sealed class EditorLiveView : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    private readonly string _directory;
    private readonly string _file;
    private readonly TimeSpan _interval;
    private readonly object _lock = new();
    private readonly Dictionary<int, StringBuilder> _arguments = new();
    private DateTime _lastSent;
    private bool _showing;
    private int _change;
    private int _changeIndex = -1;
    private ToolCallInfo? _running;

    public EditorLiveView(string directory, TimeSpan? interval = null)
    {
        _directory = directory;
        _file = Path.Combine(directory, $"live-{Guid.NewGuid():N}.json");
        _interval = interval ?? DefaultInterval;
    }

    /// <summary>Forgets any half-written call, for example when the model starts its reply again.</summary>
    public void Reset(string workspace)
    {
        lock (_lock)
        {
            _arguments.Clear();
            _changeIndex = -1;
            _running = null;
            if (_showing) Send(new LiveEdit(workspace, "cancelled", _change));
            _showing = false;
        }
    }

    /// <summary>Adds the next piece of a file-writing call.</summary>
    public void Append(string workspace, int index, string tool, string? argumentsDelta)
    {
        if (!IsFileTool(tool) || string.IsNullOrEmpty(argumentsDelta)) return;
        lock (_lock)
        {
            if (!_arguments.TryGetValue(index, out var arguments)) _arguments[index] = arguments = new StringBuilder();
            arguments.Append(argumentsDelta);
            if (DateTime.UtcNow - _lastSent < _interval) return;

            SendProgress(workspace, index, tool, PartialToolArguments.ReadStrings(arguments.ToString()));
        }
    }

    /// <summary>The whole call has arrived and is about to run.</summary>
    public void Started(string workspace, int index, ToolCallInfo call)
    {
        if (!IsFileTool(call.Name)) return;
        lock (_lock)
        {
            _running = call;
            SendProgress(workspace, index, call.Name, PartialToolArguments.ReadStrings(call.ArgumentsJson));
        }
    }

    /// <summary>The call has run: show the saved file, or take the preview away if nothing was saved.</summary>
    public void Finished(string workspace, ToolResultInfo result)
    {
        lock (_lock)
        {
            if (_running is not { } call) return;
            _running = null;
            var path = result.IsError ? null : ResolvePath(workspace, Text(call.Arguments, "path"));
            if (path is not null)
                Send(new LiveEdit(workspace, "saved", _change, call.Name, path, Line: ResultLine(result.Text)));
            else if (_showing)
                Send(new LiveEdit(workspace, "cancelled", _change));
            _showing = false;
        }
    }

    public void Dispose()
    {
        try { File.Delete(_file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsFileTool(string name) => name is "fs_write" or "fs_edit";

    private void SendProgress(string workspace, int index, string tool, IReadOnlyDictionary<string, PartialText> values)
    {
        // A path that has only half arrived would open the wrong file.
        if (!values.TryGetValue("path", out var path) || !path.Complete) return;
        if (ResolvePath(workspace, path.Value) is not { } fullPath) return;

        if (_changeIndex != index)
        {
            _changeIndex = index;
            _change++;
        }
        LiveEdit edit;
        if (tool == "fs_write")
        {
            if (!values.TryGetValue("content", out var content)) return;
            edit = new(workspace, "writing", _change, tool, fullPath, Content: content.Value);
        }
        else
        {
            var hasOldText = values.TryGetValue("oldText", out var oldText) && oldText.Complete;
            edit = new(workspace, "writing", _change, tool, fullPath,
                OldText: hasOldText ? oldText.Value : null,
                NewText: hasOldText && values.TryGetValue("newText", out var newText) ? newText.Value : null);
        }
        _showing = true;
        Send(edit);
    }

    private void Send(LiveEdit edit)
    {
        _lastSent = DateTime.UtcNow;
        var partial = _file + ".partial";
        try
        {
            Directory.CreateDirectory(_directory);
            // Some systems share the temporary folder between users, and this holds project text.
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(partial, options)) JsonSerializer.Serialize(stream, edit, NoahJson.Options);
            File.Move(partial, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Watching the file is a convenience, so the work carries on without it.
        }
    }

    /// <summary>Only files inside the project are shown.</summary>
    private static string? ResolvePath(string workspace, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fullPath = Path.GetFullPath(path, workspace);
            var relative = Path.GetRelativePath(workspace, fullPath);
            return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative) ? null : fullPath;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement arguments, string name)
        => arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /// <summary>fs_edit reports the line it changed.</summary>
    private static int? ResultLine(string text)
    {
        try
        {
            using var result = JsonDocument.Parse(text);
            return result.RootElement.ValueKind == JsonValueKind.Object
                && result.RootElement.TryGetProperty("line", out var line) && line.TryGetInt32(out var number)
                ? number : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record LiveEdit(
        string Workspace,
        string State,
        int Change,
        string? Tool = null,
        string? Path = null,
        string? Content = null,
        string? OldText = null,
        string? NewText = null,
        int? Line = null);
}

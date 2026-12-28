using System.Text.Json;
using Noah.Sdk.Json;

namespace Noah.Sdk.Tools;

/// <summary>
/// Result of a tool execution. The harness serializes <see cref="Value"/> into
/// the model-visible tool result text.
/// </summary>
public sealed class ToolResult
{
    public object? Value { get; }
    public bool IsError { get; }
    public string? Error { get; }

    /// <summary>
    /// When set, the turn ends once this step's tools have run, with this as the reply. For a
    /// tool that finishes the work, where asking the model for more would only cost time.
    /// </summary>
    public string? FinalReply { get; init; }

    private readonly string? _text;

    private ToolResult(object? value, bool isError, string? error, string? text = null)
    {
        _text = text;
        Value = value;
        IsError = isError;
        Error = error;
    }

    public static ToolResult Ok(object? value = null) => new(value, false, null);

    /// <summary>
    /// A result whose model-visible text is given separately. Plain text costs the model
    /// noticeably less than the same content escaped inside JSON.
    /// </summary>
    public static ToolResult Ok(object? value, string text) => new(value, false, null, text);

    /// <summary>A successful result that also ends the turn with the given reply.</summary>
    public static ToolResult Finish(string text, string finalReply) => new(text, false, null) { FinalReply = finalReply };

    public static ToolResult Fail(string error) => new(null, true, error);

    /// <summary>Renders the result as the text the model will observe.</summary>
    public string ToText() => IsError
        ? $"Error: {Error}"
        : _text ?? Value switch
        {
            null => "OK",
            string s => s,
            JsonElement j => j.GetRawText(),
            _ => NoahJson.SerializeForModel(Value),
        };
}
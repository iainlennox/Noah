using System.Text.Json.Nodes;
using Noah.Sdk.Json;

namespace Noah.Core.Rpc;

/// <summary>Minimal JSON-RPC 2.0 wire model used by RPC mode over stdio/IPC.</summary>
public sealed class RpcException : Exception
{
    public int Code { get; }

    public RpcException(int code, string message) : base(message)
    {
        Code = code;
    }
}

public sealed record RpcErrorData(int Code, string Message);

public sealed record RpcResponse(string? Id, object? Result, RpcErrorData? Error)
{
    /// <summary>Renders the full response JSON, or an empty string for notifications.</summary>
    public string ToJsonString(bool hasId)
    {
        if (!hasId) return string.Empty;
        var node = new JsonObject { ["jsonrpc"] = "2.0" };
        node["id"] = Id is null ? null : JsonNode.Parse(Id);
        if (Error is null)
        {
            node["result"] = Result switch
            {
                null => null,
                string s => JsonValue.Create(s),
                _ => JsonNode.Parse(NoahJson.Serialize(Result)),
            };
        }
        else
        {
            node["error"] = new JsonObject { ["code"] = Error.Code, ["message"] = Error.Message };
        }
        return node.ToJsonString(NoahJson.Options);
    }
}

public static class RpcExtensions
{
    public static string Notification(string method, object? parameters)
    {
        var node = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        node["params"] = JsonNode.Parse(NoahJson.Serialize(parameters ?? new { }));
        return node.ToJsonString(NoahJson.Options);
    }
}
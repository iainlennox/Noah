using Noah.Sdk.Agent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Sdk.Json;
using Noah.Sdk.Models;

using AgentEvent = Noah.Sdk.Agent.AgentEvent;

namespace Noah.Core.Rpc;

/// <summary>
/// RPC mode: JSON-RPC 2.0 over stdin/stdout. Enables IDE extensions, external
/// daemons and non-C# hosts to drive the harness as a subprocess.
/// </summary>
public sealed class RpcServer
{
    private readonly Agent _agent;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly object _writeLock = new();
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object>>> _methods;
    private readonly SessionFileStore? _store;
    private readonly string _version;

    public RpcServer(Agent agent, SessionFileStore? store = null, string version = "0.1.0")
        : this(Console.In, Console.Out, agent, store, version)
    {
    }

    public RpcServer(TextReader input, TextWriter output, Agent agent, SessionFileStore? store = null, string version = "0.1.0")
    {
        _input = input;
        _output = output;
        _agent = agent;
        _store = store;
        _version = version;
        _methods = BuildMethods();
    }

    private Dictionary<string, Func<JsonElement, CancellationToken, Task<object>>> BuildMethods()
    {
        return new Dictionary<string, Func<JsonElement, CancellationToken, Task<object>>>(StringComparer.Ordinal)
        {
            ["system/ping"] = (_, _) => Task.FromResult<object>(new { pong = true, version = _version }),
            ["system/version"] = (_, _) => Task.FromResult<object>(new { name = "irl", version = _version }),
            ["session/info"] = (_, ct) => SessionInfoAsync(ct),
            ["message/send"] = (p, ct) => MessageSendAsync(p, ct),
            ["message/cancel"] = (_, _) =>
            {
                _agent.CancelCurrent();
                return Task.FromResult<object>(new { cancelled = true });
            },
            ["tools/list"] = (_, _) => Task.FromResult<object>(new { tools = _agent.Tools.Schemas.Select(s => new { s.Name, s.Description }) }),
            ["skills/list"] = (_, _) => Task.FromResult<object>(new { skills = _agent.Skills.ListSkills() }),
            ["session/branch"] = (p, _) => BranchAsync(p),
            ["session/tree"] = (_, _) => TreeAsync(),
            ["session/navigate"] = (p, _) => NavigateAsync(p),
            ["session/export"] = (p, _) => ExportAsync(p),
            ["session/save"] = (_, _) => SaveAsync(),
        };
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var _ = _agent.Subscribe(WriteEventNotification);
        var running = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await _input.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            // Concurrent dispatch so message/cancel can interrupt message/send.
            running.Add(Task.Run(() => DispatchLineAsync(line, ct), CancellationToken.None));
        }

        try { await Task.WhenAll(running).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task DispatchLineAsync(string line, CancellationToken ct)
    {
        string? id = null;
        var hasId = false;
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowTrailingCommas = true });
            var root = doc.RootElement;
            hasId = root.TryGetProperty("id", out var idElement);
            id = hasId ? idElement.GetRawText() : null;

            if (!root.TryGetProperty("method", out var methodElement))
                throw new RpcException(-32600, "Invalid request: missing 'method'.");
            var method = methodElement.GetString() ?? string.Empty;
            var parameters = root.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null
                ? p.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();

            if (!_methods.TryGetValue(method, out var handler))
                throw new RpcException(-32601, $"Method '{method}' not found.");

            var result = await handler(parameters, ct).ConfigureAwait(false);
            WriteResponse(new RpcResponse(id, result, null), hasId);
        }
        catch (RpcException rex)
        {
            WriteResponse(new RpcResponse(id, null, new RpcErrorData(rex.Code, rex.Message)), hasId);
        }
        catch (OperationCanceledException)
        {
            WriteResponse(new RpcResponse(id, null, new RpcErrorData(-32800, "Request cancelled.")), hasId);
        }
        catch (Exception ex)
        {
            WriteResponse(new RpcResponse(id, null, new RpcErrorData(-32603, ex.Message)), hasId);
        }
    }

    private void WriteResponse(RpcResponse response, bool hasId)
    {
        var json = response.ToJsonString(hasId);
        if (string.IsNullOrEmpty(json)) return;
        lock (_writeLock)
        {
            _output.WriteLine(json);
            _output.Flush();
        }
    }

    private void WriteEventNotification(AgentEvent e)
    {
        if (e.Kind == AgentEventKind.ModelRequest) Persist();
        var parameters = new { seq = Guid.NewGuid().ToString("N"), @event = e };
        lock (_writeLock)
        {
            _output.WriteLine(RpcExtensions.Notification("message/event", parameters));
            _output.Flush();
        }
    }

    private Task<object> SessionInfoAsync(CancellationToken ct)
    {
        _ = ct;
        return Task.FromResult<object>(new
        {
            id = _agent.SessionId,
            cwd = _agent.WorkingDirectory,
            model = _agent.Model,
            busy = _agent.IsBusy,
            current = _agent.Tree.CurrentId,
            nodes = _agent.Tree.AllNodes(),
        });
    }

    private async Task<object> MessageSendAsync(JsonElement parameters, CancellationToken ct)
    {
        IReadOnlyList<ChatMessage> messages;
        if (parameters.TryGetProperty("messages", out var messagesEl) && messagesEl.ValueKind == JsonValueKind.Array)
        {
            messages = JsonSerializer.Deserialize<IReadOnlyList<RawMessage>>(messagesEl.GetRawText(), NoahJson.Options)!
                .Select(m => m.ToChatMessage())
                .ToList();
        }
        else if (parameters.TryGetProperty("text", out var textEl))
        {
            messages = new[] { ChatMessage.User(textEl.GetString() ?? string.Empty) };
        }
        else
        {
            throw new RpcException(-32602, "message/send requires 'text' or 'messages'.");
        }
        var response = await _agent.SendAsync(messages, ct).ConfigureAwait(false);
        Persist();
        return new { ok = response.Ok, text = response.Text, messageCount = response.MessageCount, error = response.Error };
    }

    private Task<object> BranchAsync(JsonElement parameters)
    {
        var nodeId = parameters.GetProperty("nodeId").GetGuid();
        _agent.Branch(nodeId);
        Persist();
        return Task.FromResult<object>(new { current = _agent.Tree.CurrentId });
    }

    private Task<object> NavigateAsync(JsonElement parameters)
    {
        var nodeId = parameters.GetProperty("nodeId").GetGuid();
        var label = parameters.TryGetProperty("label", out var l) ? l.GetString() : null;
        _agent.Branch(nodeId, label);
        return Task.FromResult<object>(new { current = _agent.Tree.CurrentId });
    }

    private Task<object> TreeAsync()
        => Task.FromResult<object>(new
        {
            current = _agent.Tree.CurrentId,
            root = _agent.Tree.RootId,
            nodes = _agent.Tree.AllNodes(),
        });

    private Task<object> ExportAsync(JsonElement parameters)
    {
        var html = parameters.TryGetProperty("html", out var h) && h.GetBoolean();
        return Task.FromResult<object>(new
        {
            json = SessionExporter.ToJson(_agent.Tree),
            html = html ? SessionExporter.ToHtml(_agent.Tree) : null,
        });
    }

    private Task<object> SaveAsync()
    {
        Persist();
        return Task.FromResult<object>(new { saved = _store is not null, path = _store?.FilePath });
    }

    private void Persist()
    {
        try { _store?.Save(_agent.Tree); }
        catch { /* session persistence must never break RPC */ }
    }

    private sealed record RawMessage(string Role, string? Content, string? ToolCallId)
    {
        public ChatMessage ToChatMessage() => Role switch
        {
            "system" => ChatMessage.System(Content ?? string.Empty),
            "assistant" => ChatMessage.Assistant(Content ?? string.Empty),
            "tool" => ChatMessage.Tool(Content ?? string.Empty, ToolCallId ?? string.Empty, string.Empty),
            _ => ChatMessage.User(Content ?? string.Empty),
        };
    }
}
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Sdk.Agent;
using Noah.Sdk.Json;

namespace Noah.Cli;

/// <summary>
/// Print/JSON (CLI) mode: non-interactive. Emits a JSONL event stream on
/// stdout so the harness pipes trivially:
/// <c>irl -p "query" --mode json | jq .kind</c>
/// </summary>
public static class JsonMode
{
    public static async Task<int> RunAsync(
        Agent agent,
        string? prompt,
        TextWriter output,
        SessionFileStore? store = null,
        CancellationToken ct = default)
    {
        using var subscription = agent.Subscribe(ev =>
        {
            if (ev.Kind == AgentEventKind.ModelRequest) Persist(agent, store);
            WriteEvent(output, ev);
        });

        var senders = prompt is not null
            ? new[] { prompt }
            : await ReadStdinLinesAsync(ct).ConfigureAwait(false);

        foreach (var sender in senders)
        {
            if (string.IsNullOrWhiteSpace(sender)) continue;
            var response = await agent.SendAsync(sender, ct).ConfigureAwait(false);
            Persist(agent, store);
            output.WriteLine(NoahJson.Serialize(new
            {
                ts = DateTimeOffset.UtcNow,
                kind = "response",
                ok = response.Ok,
                messageCount = response.MessageCount,
                text = response.Text,
                error = response.Error,
            }));
            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        return 0;
    }

    private static void Persist(Agent agent, SessionFileStore? store)
    {
        try { store?.Save(agent.Tree); }
        catch { /* persistence must never break JSON mode */ }
    }

    private static async Task<string[]> ReadStdinLinesAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        string? line;
        while ((line = await Console.In.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            lines.Add(line);
        return lines.ToArray();
    }

    private static void WriteEvent(TextWriter output, AgentEvent e)
    {
        output.WriteLine(NoahJson.Serialize(new
        {
            ts = DateTimeOffset.UtcNow,
            kind = e.Kind.ToString().ToLowerInvariant(),
            text = e.Text,
            toolCall = e.ToolCall is null ? null : new { e.ToolCall.Id, e.ToolCall.Name, Arguments = e.ToolCall.ArgumentsJson },
            toolResult = e.ToolResult,
            stats = e.Kind == AgentEventKind.TurnStats && e.Message is not null
                ? new { finishReason = e.Message.FinishReason, inputTokens = e.Message.InputTokens, outputTokens = e.Message.OutputTokens, cachedTokens = e.Message.CachedTokens }
                : null,
        }));
        output.Flush();
    }
}
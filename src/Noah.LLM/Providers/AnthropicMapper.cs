using System.Text.Json.Nodes;
using Noah.Sdk.Models;

namespace Noah.LLM.Providers;

/// <summary>
/// Maps the harness's normalized messages into Anthropic's wire shape: system
/// blocks on top, alternating user/assistant turns, and <c>tool_result</c>
/// content blocks folded into the user turn that follows a <c>tool_use</c>.
/// </summary>
public static class AnthropicMapper
{
    public static (JsonArray? System, JsonArray Messages) Map(IReadOnlyList<ChatMessage> messages)
    {
        var system = new JsonArray();
        var result = new JsonArray();
        var pendingToolResults = new List<(string id, string content)>();

        void FlushToolResults()
        {
            if (pendingToolResults.Count == 0) return;
            var contentBlocks = new JsonArray();
            foreach (var (id, content) in pendingToolResults)
            {
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = id,
                    ["content"] = content,
                });
            }
            result.Add(new JsonObject { ["role"] = "user", ["content"] = contentBlocks });
            pendingToolResults.Clear();
        }

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case MessageRole.System:
                    system.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content ?? "" });
                    break;

                case MessageRole.User:
                    FlushToolResults();
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = message.Content ?? "" });
                    break;

                case MessageRole.Assistant:
                    FlushToolResults();
                    var blocks = new JsonArray();
                    if (!string.IsNullOrEmpty(message.Content))
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                    if (message.ToolCalls is not null)
                    {
                        foreach (var call in message.ToolCalls)
                        {
                            blocks.Add(new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = call.Id,
                                ["name"] = call.Name,
                                ["input"] = Nodes.Parse(call.ArgumentsJson) ?? new JsonObject(),
                            });
                        }
                    }
                    result.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
                    break;

                case MessageRole.Tool:
                    pendingToolResults.Add((message.ToolCallId ?? "", message.Content ?? ""));
                    break;
            }
        }

        FlushToolResults();
        return (system.Count == 0 ? null : system, result);
    }

    private static class Nodes
    {
        public static JsonNode? Parse(string raw)
        {
            try { return JsonNode.Parse(raw); }
            catch { return null; }
        }
    }
}
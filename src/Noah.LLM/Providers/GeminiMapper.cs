using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.LLM.Providers;

/// <summary>
/// Maps the harness's normalized messages into Gemini's <c>generateContent</c>
/// wire shape: a <c>systemInstruction</c> block, role-alternating <c>contents</c>
/// with typed <c>parts</c>, and <c>functionResponse</c> parts folded into the
/// user turn that follows a <c>functionCall</c>.
/// </summary>
public static class GeminiMapper
{
    public static (JsonObject? SystemInstruction, JsonArray Contents) Map(IReadOnlyList<ChatMessage> messages)
    {
        var systemParts = new JsonArray();
        var contents = new JsonArray();

        void AppendContent(string role, JsonArray parts)
        {
            if (parts.Count == 0) return;
            // Gemini expects alternating user/model turns; merge consecutive
            // same-role messages (e.g. parallel tool results) into one content.
            if (contents.Count > 0
                && contents[^1] is JsonObject last
                && last["role"]?.GetValue<string>() == role
                && last["parts"] is JsonArray existing)
            {
                foreach (var part in parts) existing.Add(part!.DeepClone());
                return;
            }
            contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case MessageRole.System:
                    systemParts.Add(new JsonObject { ["text"] = message.Content ?? "" });
                    break;

                case MessageRole.User:
                    AppendContent("user", new JsonArray { new JsonObject { ["text"] = message.Content ?? "" } });
                    break;

                case MessageRole.Assistant:
                {
                    var parts = new JsonArray();
                    if (!string.IsNullOrEmpty(message.Content))
                        parts.Add(new JsonObject { ["text"] = message.Content });
                    if (message.ToolCalls is not null)
                    {
                        foreach (var call in message.ToolCalls)
                        {
                            parts.Add(new JsonObject
                            {
                                ["functionCall"] = new JsonObject
                                {
                                    ["name"] = call.Name,
                                    ["args"] = ParseObject(call.ArgumentsJson),
                                },
                            });
                        }
                    }
                    AppendContent("model", parts);
                    break;
                }

                case MessageRole.Tool:
                {
                    // Gemini matches results to calls by function name, not id.
                    var parts = new JsonArray
                    {
                        new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"] = message.Name ?? "",
                                ["response"] = ResponseBody(message.Content),
                            },
                        },
                    };
                    AppendContent("user", parts);
                    break;
                }
            }
        }

        var systemInstruction = systemParts.Count == 0
            ? null
            : new JsonObject { ["parts"] = systemParts };
        return (systemInstruction, contents);
    }

    /// <summary>
    /// Converts tool schemas into Gemini <c>functionDeclarations</c>, dropping
    /// JSON Schema keywords the API rejects (e.g. <c>additionalProperties</c>).
    /// </summary>
    public static JsonArray ToFunctionDeclarations(IReadOnlyList<ToolSchema> tools)
    {
        var declarations = new JsonArray();
        foreach (var tool in tools)
        {
            var declaration = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? "",
            };
            if (tool.Parameters is not null)
            {
                var schema = JsonNode.Parse(tool.Parameters.RootElement.GetRawText());
                declaration["parameters"] = SanitizeSchema(schema);
            }
            declarations.Add(declaration);
        }
        return declarations;
    }

    private static readonly HashSet<string> UnsupportedSchemaKeys = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$defs", "$ref", "definitions", "additionalProperties",
        "patternProperties", "unevaluatedProperties", "additionalItems",
        "title", "default", "examples", "const",
    };

    private static JsonNode? SanitizeSchema(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var cleanObject = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    if (UnsupportedSchemaKeys.Contains(key)) continue;
                    cleanObject[key] = SanitizeSchema(value);
                }
                return cleanObject;

            case JsonArray array:
                var cleanArray = new JsonArray();
                foreach (var item in array) cleanArray.Add(SanitizeSchema(item));
                return cleanArray;

            default:
                return node?.DeepClone();
        }
    }

    private static JsonNode ParseObject(string raw)
    {
        try
        {
            return JsonNode.Parse(raw) is JsonObject parsed ? parsed : new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static JsonNode ResponseBody(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return new JsonObject { ["result"] = "" };
        try
        {
            return JsonNode.Parse(content!) is JsonObject parsed ? parsed : new JsonObject { ["result"] = content };
        }
        catch (JsonException)
        {
            return new JsonObject { ["result"] = content };
        }
    }
}

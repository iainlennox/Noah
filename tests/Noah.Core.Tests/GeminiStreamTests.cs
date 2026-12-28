using System.Text.Json;
using System.Text.Json.Nodes;
using Noah.LLM.Providers;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class GeminiStreamTests
{
    [Fact]
    public async Task ContentDeltasFinishReasonAndUsage_AreCaptured()
    {
        var options = new LlmProviderOptions { Model = "gemini-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Hello\"}]}}]}\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\" world\"}]}}]}\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[]},\"finishReason\":\"STOP\"}]," +
            "\"usageMetadata\":{\"promptTokenCount\":10,\"candidatesTokenCount\":5,\"cachedContentTokenCount\":4}}\n";
        var client = new GeminiClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var collected = new List<string>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            d => { if (d.ContentDelta is not null) collected.Add(d.ContentDelta); },
            CancellationToken.None);

        Assert.Equal("Hello world", message.Content);
        Assert.Equal(new[] { "Hello", " world" }, collected);
        Assert.Equal("stop", message.FinishReason);
        Assert.Equal(10, message.InputTokens);
        Assert.Equal(5, message.OutputTokens);
        Assert.Equal(4, message.CachedTokens);
    }

    [Fact]
    public async Task MaxTokensFinishReason_IsNormalizedToLength()
    {
        var options = new LlmProviderOptions { Model = "gemini-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"partial\"}]}," +
            "\"finishReason\":\"MAX_TOKENS\"}]}\n";
        var client = new GeminiClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal("length", message.FinishReason);
    }

    [Fact]
    public async Task FunctionCall_IsMappedToToolCallWithArgs()
    {
        var options = new LlmProviderOptions { Model = "gemini-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[" +
            "{\"functionCall\":{\"name\":\"shell_exec\",\"args\":{\"command\":\"echo hi\"}}}]}," +
            "\"finishReason\":\"STOP\"}]}\n";
        var client = new GeminiClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var deltas = new List<ToolCallDeltaInfo>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            d => { if (d.ToolCallDelta is not null) deltas.Add(d.ToolCallDelta); },
            CancellationToken.None);

        var call = Assert.Single(message.ToolCalls!);
        Assert.Equal("shell_exec", call.Name);
        Assert.False(string.IsNullOrEmpty(call.Id));
        Assert.Contains("\"echo hi\"", call.ArgumentsJson);
        Assert.Equal("shell_exec", Assert.Single(deltas).NameDelta);
    }

    [Fact]
    public async Task ReplayedFunctionCalls_AreDeduplicated()
    {
        var options = new LlmProviderOptions { Model = "gemini-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"fs_list\",\"args\":{\"path\":\".\"}}}]}}]}\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"fs_list\",\"args\":{\"path\":\".\"}}}]}," +
            "\"finishReason\":\"STOP\"}]}\n";
        var client = new GeminiClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Single(message.ToolCalls!);
    }

    [Fact]
    public async Task ThoughtParts_AreDeliveredAsReasoning()
    {
        var options = new LlmProviderOptions { Model = "gemini-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"weighing\",\"thought\":true}]}}]}\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"answer\"}]},\"finishReason\":\"STOP\"}]}\n";
        var client = new GeminiClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var reasoning = new List<string>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            d => { if (d.ReasoningDelta is not null) reasoning.Add(d.ReasoningDelta); },
            CancellationToken.None);

        Assert.Equal("weighing", Assert.Single(reasoning));
        Assert.Equal("answer", message.Content);
    }

    [Fact]
    public void Mapper_PutsSystemOnTopAndFoldsToolResultsByName()
    {
        var messages = new List<ChatMessage>
        {
            ChatMessage.System("be brief"),
            ChatMessage.User("list files"),
            ChatMessage.Assistant(null, new[] { new ToolCallInfo("id-1", "fs_list", Json("{\"path\":\".\"}")) }),
            ChatMessage.Tool("{\"files\":[]}", "id-1", "fs_list"),
        };

        var (system, contents) = GeminiMapper.Map(messages);

        Assert.NotNull(system);
        Assert.Equal("be brief", system!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(3, contents.Count);
        Assert.Equal("user", contents[0]!["role"]!.GetValue<string>());
        Assert.Equal("model", contents[1]!["role"]!.GetValue<string>());
        Assert.Equal("fs_list", contents[1]!["parts"]![0]!["functionCall"]!["name"]!.GetValue<string>());
        Assert.Equal("user", contents[2]!["role"]!.GetValue<string>());
        var response = contents[2]!["parts"]![0]!["functionResponse"]!;
        Assert.Equal("fs_list", response["name"]!.GetValue<string>());
    }

    [Fact]
    public void Mapper_MergesConsecutiveToolResultsIntoOneUserTurn()
    {
        var messages = new List<ChatMessage>
        {
            ChatMessage.User("run both"),
            ChatMessage.Assistant(null, new[]
            {
                new ToolCallInfo("id-1", "a", Json("{}")),
                new ToolCallInfo("id-2", "b", Json("{}")),
            }),
            ChatMessage.Tool("one", "id-1", "a"),
            ChatMessage.Tool("two", "id-2", "b"),
        };

        var (_, contents) = GeminiMapper.Map(messages);

        Assert.Equal(3, contents.Count);
        var toolParts = (JsonArray)contents[2]!["parts"]!;
        Assert.Equal(2, toolParts.Count);
        Assert.Equal("a", toolParts[0]!["functionResponse"]!["name"]!.GetValue<string>());
        Assert.Equal("b", toolParts[1]!["functionResponse"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void FunctionDeclarations_DropUnsupportedSchemaKeywords()
    {
        using var parameters = JsonDocument.Parse(
            "{\"$schema\":\"https://json-schema.org/draft/2020-12/schema\",\"type\":\"object\"," +
            "\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}");

        var declarations = GeminiMapper.ToFunctionDeclarations(
            new[] { new ToolSchema("fs_list", "list files", parameters) });

        var schema = declarations[0]!["parameters"]!;
        Assert.Null(schema["$schema"]);
        Assert.Null(schema["additionalProperties"]);
        Assert.Equal("string", schema["properties"]!["path"]!["type"]!.GetValue<string>());
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();
}

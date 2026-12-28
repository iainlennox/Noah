using System.Text.Json;
using Noah.Core.Engine;
using Noah.Core.Rpc;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public class RpcServerTests
{
    [Fact]
    public async Task Ping_ReturnsPong()
    {
        var (agent, _) = CreateAgent();
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":1,"method":"system/ping","params":{}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());
        Assert.Equal("test", doc.RootElement.GetProperty("result").GetProperty("version").GetString());
    }

    [Fact]
    public async Task UnknownMethod_ReturnsError()
    {
        var (agent, _) = CreateAgent();
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":7,"method":"nope/exist","params":{}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task MessageSend_ReturnsResponse()
    {
        var (agent, llm) = CreateAgent();
        llm.Enqueue(Noah.Sdk.Models.ChatMessage.Assistant("hi there"));
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":2,"method":"message/send","params":{"text":"hello"}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var doc = JsonDocument.Parse(lines[^1]);
        Assert.Equal("hi there", doc.RootElement.GetProperty("result").GetProperty("text").GetString());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task ToolsList_IncludesBuiltinTools()
    {
        var (agent, _) = CreateAgent();
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        var names = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("skill_load", names);
        Assert.Contains("util_now", names);
    }

    [Fact]
    public async Task MalformedRequest_ReturnsInvalidRequest()
    {
        var (agent, _) = CreateAgent();
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":4,"params":{}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SessionInfo_ReportsModel()
    {
        var (agent, _) = CreateAgent();
        var output = new StringWriter();
        var server = new RpcServer(
            new StringReader("""{"jsonrpc":"2.0","id":5,"method":"session/info","params":{}}""" + "\n"),
            output, agent, null, "test");

        await server.RunAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        Assert.Equal("test-model", doc.RootElement.GetProperty("result").GetProperty("model").GetString());
    }

    private static (Agent, FakeLlm) CreateAgent()
    {
        var llm = new FakeLlm();
        var options = new Noah.Sdk.LLM.LlmProviderOptions { Model = "test-model" };
        var agent = new AgentBuilder
        {
            WorkingDirectory = Directory.GetCurrentDirectory(),
            LlmClient = llm,
            Options = options,
            PreferSummarizingCompactor = false,
            SessionFilePath = null,
        }.Build();
        return (agent, llm);
    }
}
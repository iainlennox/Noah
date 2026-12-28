using System.Net;
using System.Text.Json;
using Noah.LLM.Providers;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class ChatCompletionsStreamTests
{
    [Fact]
    public async Task ToolNameAndId_SurviveAcrossDeltaChunks()
    {
        var stream =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"type\":\"function\",\"function\":{\"name\":\"shell_exec\",\"arguments\":\"\"}}]}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"command\\\":\\\"echo hi\\\"}\"}}]}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n" +
            "data: [DONE]\n";

        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var deltas = new List<ToolCallDeltaInfo>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            delta =>
            {
                if (delta.ToolCallDelta is not null) deltas.Add(delta.ToolCallDelta);
            }, CancellationToken.None);

        var call = Assert.Single(message.ToolCalls!);
        Assert.Equal("shell_exec", call.Name);
        Assert.Equal("call_abc", call.Id);
        Assert.Contains("\"echo hi\"", call.ArgumentsJson);
        Assert.Equal("shell_exec", deltas[0].NameDelta);
        Assert.Equal("{\"command\":\"echo hi\"}", deltas[1].ArgumentsDelta);
    }

    [Fact]
    public async Task ContentDeltas_Accumulate()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\" world\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var collected = new List<string>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            d => { if (d.ContentDelta is not null) collected.Add(d.ContentDelta); },
            CancellationToken.None);

        Assert.Equal("Hello world", message.Content);
        Assert.Equal(new[] { "Hello", " world" }, collected);
    }

    [Fact]
    public async Task FinishReason_IsTheStopToken_TruncatesTrailingGarbage()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        // The provider completes the answer, emits finish_reason: stop, and then
        // (the OpenAI-compatible regression) keeps the stream open and re-emits
        // a stray tool_calls fragment after the turn already ended. The client
        // must stop at the finish_reason so the agent loop does not restart the
        // same turn and re-stream the same sentence indefinitely.
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"In the current directory, there is one document: \"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"WeatherAppPlan.md\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"In the current directory, there is one document: \"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"fs_list\",\"arguments\":\"{}\"}}]}}]}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal("In the current directory, there is one document: WeatherAppPlan.md", message.Content);
        Assert.Null(message.ToolCalls);
    }

    [Fact]
    public async Task FinishReasonAndUsage_AreCaptured()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":7,\"total_tokens\":147}}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal("stop", message.FinishReason);
        Assert.Equal(140, message.InputTokens);
        Assert.Equal(7, message.OutputTokens);
    }

    [Fact]
    public async Task CachedPromptTokens_AreCaptured()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":7,\"total_tokens\":147,\"prompt_tokens_details\":{\"cached_tokens\":128}}}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal(140, message.InputTokens);
        Assert.Equal(128, message.CachedTokens);
    }

    [Fact]
    public async Task UsageWithoutCacheDetails_LeavesCachedTokensNull()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":7}}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Null(message.CachedTokens);
    }

    [Fact]
    public async Task ReasoningContentField_IsDeliveredAsReasoning()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        // DeepSeek-style gateways stream reasoning under "reasoning_content",
        // not "reasoning"; both must surface as reasoning deltas.
        var stream =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"weighing options\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var reasoning = new List<string>();
        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            d => { if (d.ReasoningDelta is not null) reasoning.Add(d.ReasoningDelta); },
            CancellationToken.None);

        Assert.Equal("weighing options", Assert.Single(reasoning));
        Assert.Equal("answer", message.Content);
    }

    [Fact]
    public async Task RawChunks_AreDeliveredVerbatim()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));
        var raw = new List<string>();

        await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options, OnRawChunk: raw.Add),
            null, CancellationToken.None);

        Assert.Equal(stream.Split('\n', StringSplitOptions.RemoveEmptyEntries), raw);
    }

    [Fact]
    public async Task NullValuedUsageAndToolCalls_DontCrashTheStream()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        // Some providers emit explicit nulls for usage, choice, delta or
        // tool call fields; the client must tolerate them instead of throwing.
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"explaining \"}}],\"usage\":null}\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_x\",\"function\":null}]}}]}\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":null}]}\n" +
            "data: {\"choices\":null}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"then done\"},\"finish_reason\":\"stop\"}],\"usage\":null}\n" +
            "data: [DONE]\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal("explaining then done", message.Content);
        Assert.Null(message.ToolCalls);
        Assert.Equal("stop", message.FinishReason);
    }

    [Fact]
    public async Task ConfiguredHeaders_AreSent()
    {
        var options = new LlmProviderOptions
        {
            Model = "gpt-test",
            BaseUrl = "http://provider.test",
            Headers = new Dictionary<string, string> { ["x-opencode-session"] = "sess-1" },
        };
        var handler = new CapturingHttpHandler(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n");
        var client = new ChatCompletionsClient(options, new HttpClient(handler));

        await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.NotNull(handler.Request);
        Assert.True(handler.Request!.Headers.TryGetValues("x-opencode-session", out var values));
        Assert.Equal("sess-1", Assert.Single(values!));
        Assert.NotEmpty(handler.Request.Headers.UserAgent);
    }

    [Fact]
    public async Task ExtraBody_IsSentWithoutReplacingNoahsOwnFields()
    {
        var extra = JsonDocument.Parse("""{"reasoning_effort":"low","provider":{"quantizations":["int4"]},"model":"other","stream":false}""");
        var options = new LlmProviderOptions
        {
            Model = "gpt-test",
            BaseUrl = "http://provider.test",
            ExtraBody = extra.RootElement.EnumerateObject().ToDictionary(field => field.Name, field => field.Value),
        };
        var handler = new CapturingHttpHandler(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n");
        var client = new ChatCompletionsClient(options, new HttpClient(handler));

        for (var request = 0; request < 2; request++)
            await client.CompleteAsync(
                new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
                null, CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("low", body.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.Equal("int4", body.RootElement.GetProperty("provider").GetProperty("quantizations")[0].GetString());
        Assert.Equal("gpt-test", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task RequestOutputAllowance_OverridesClientDefault()
    {
        var clientOptions = new LlmProviderOptions
        {
            Model = "gpt-test",
            BaseUrl = "http://provider.test",
            MaxTokens = 256,
        };
        var requestOptions = clientOptions with { MaxTokens = 1024 };
        var handler = new CapturingHttpHandler(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n");
        var client = new ChatCompletionsClient(clientOptions, new HttpClient(handler));

        await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), requestOptions),
            null, CancellationToken.None);

        Assert.Contains("\"max_tokens\":1024", handler.Body);
    }

    [Fact]
    public async Task FinishReason_TerminatesWithoutDone()
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        // Some providers never send [DONE]; the finish_reason chunk is the only
        // signal the turn ended. The client must terminate there, not at EOF.
        var stream =
            "data: {\"choices\":[{\"delta\":{\"content\":\"done speaking\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n";
        var client = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream)));

        var message = await client.CompleteAsync(
            new ChatRequest(new[] { ChatMessage.User("hi") }, Array.Empty<ToolSchema>(), options),
            null, CancellationToken.None);

        Assert.Equal("done speaking", message.Content);
        Assert.Null(message.ToolCalls);
    }

    private const string AnswerThenFinish =
        "data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n" +
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n";

    [Fact]
    public async Task Usage_IsRead_WhenItArrivesAfterTheFinishReason()
    {
        // llama.cpp and OpenAI send usage in its own chunk, with empty choices.
        var message = await CompleteAsync(new FakeHttpHandler(AnswerThenFinish +
            "data: {\"choices\":[{\"delta\":{\"content\":\" stray\"}}]}\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":7,\"prompt_tokens_details\":{\"cached_tokens\":90}}}\n" +
            "data: [DONE]\n"), CancellationToken.None);

        Assert.Equal("done", message.Content);
        Assert.Equal((140, 7, 90), (message.InputTokens, message.OutputTokens, message.CachedTokens));
    }

    [Fact]
    public async Task FinishReason_EndsTheAnswer_WhenTheStreamStaysOpenWithoutUsage()
    {
        var message = await CompleteAsync(new OpenStreamHandler(AnswerThenFinish), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("done", message.Content);
        Assert.Null(message.InputTokens);
    }

    [Fact]
    public async Task Cancellation_StillPropagates_WhileTheStreamIsOpen()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompleteAsync(
            new OpenStreamHandler("data: {\"choices\":[{\"delta\":{\"content\":\"par\"}}]}\n"), cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(20)));
    }

    private static Task<ChatMessage> CompleteAsync(HttpMessageHandler handler, CancellationToken ct)
    {
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        return new ChatCompletionsClient(options, new HttpClient(handler)).CompleteAsync(
            new ChatRequest([ChatMessage.User("hi")], Array.Empty<ToolSchema>(), options), null, ct);
    }
}

/// <summary>Sends its content, then holds the connection open until cancelled.</summary>
internal sealed class OpenStreamHandler(string content) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new OpenStream(System.Text.Encoding.UTF8.GetBytes(content))),
        });

    private sealed class OpenStream(byte[] content) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await base.ReadAsync(buffer, ct);
            if (read == 0) await Task.Delay(Timeout.Infinite, ct);
            return read;
        }
    }
}

internal sealed class FakeHttpHandler(string content) : HttpMessageHandler
{
    private readonly string _content = content;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_content),
        });
}

internal sealed class CapturingHttpHandler(string content) : HttpMessageHandler
{
    private readonly string _content = content;

    public HttpRequestMessage? Request { get; private set; }
    public string? Body { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Request = request;
        Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_content),
        };
    }
}

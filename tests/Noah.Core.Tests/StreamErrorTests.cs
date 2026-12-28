using System.Net;
using Noah.LLM.Providers;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

/// <summary>A model server that fails after it has started to answer sends the error in the stream.</summary>
public sealed class StreamErrorTests
{
    private static readonly LlmProviderOptions Options = new() { Model = "test", ApiKey = "test", BaseUrl = "http://localhost" };
    private static readonly ChatRequest Request = new([ChatMessage.User("go")], [], Options);

    private static HttpClient Stream(string line) => new(new FakeHttpHandler(line + "\n\n"));

    [Fact]
    public async Task LlamaServerComputeError_IsAServerError()
    {
        var client = new ChatCompletionsClient(Options, Stream(
            """data: {"error":{"code":500,"message":"Compute error.","type":"server_error"}}"""));

        var error = await Assert.ThrowsAsync<LlmProviderException>(() => client.CompleteAsync(Request, null, default));

        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        Assert.Contains("Compute error.", error.Message);
    }

    [Theory]
    [InlineData("""{"code":400,"message":"too long","type":"invalid_request_error"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"code":"overloaded","type":"rate_limit_error"}""", HttpStatusCode.TooManyRequests)]
    public async Task OtherErrors_KeepTheirOwnStatus(string body, HttpStatusCode expected)
    {
        var client = new ChatCompletionsClient(Options, Stream($$"""data: {"error":{{body}}}"""));

        var error = await Assert.ThrowsAsync<LlmProviderException>(() => client.CompleteAsync(Request, null, default));

        Assert.Equal(expected, error.StatusCode);
    }

    [Theory]
    [InlineData("\"the runner stopped\"")]
    [InlineData("""{"message":"unknown"}""")]
    public async Task AnErrorWithoutAKnownKind_IsStillReported(string body)
    {
        var client = new ChatCompletionsClient(Options, Stream($$"""data: {"error":{{body}}}"""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteAsync(Request, null, default));

        Assert.StartsWith("Provider error: ", error.Message);
    }

    [Fact]
    public async Task AnthropicOverload_IsTemporary()
    {
        var client = new AnthropicClient(Options, Stream(
            """data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""));

        var error = await Assert.ThrowsAsync<LlmProviderException>(() => client.CompleteAsync(Request, null, default));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Fact]
    public async Task GeminiServerError_IsAServerError()
    {
        var client = new GeminiClient(Options, Stream("""data: {"error":{"code":503,"message":"busy"}}"""));

        var error = await Assert.ThrowsAsync<LlmProviderException>(() => client.CompleteAsync(Request, null, default));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }
}

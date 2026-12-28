using System.Net;
using Noah.Core.Engine;
using Noah.Core.Guards;
using Noah.LLM.Providers;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public class RepetitionGuardTests
{
    [Fact]
    public void SameBlockRepeated_TriggersOnceThresholdCrossed()
    {
        var guard = new RepetitionGuard(3);
        const string sentence = "In the **.irl** directory, there is one document: ";

        Assert.Null(guard.Check(sentence)); // 1
        Assert.Null(guard.Check(sentence)); // 2
        Assert.Null(guard.Check(sentence)); // 3
        Assert.NotNull(guard.Check(sentence)); // 4 = repeats + 1
    }

    [Fact]
    public void DiverseDeltas_NeverTrigger()
    {
        var guard = new RepetitionGuard(5);
        for (var i = 0; i < 500; i++)
            Assert.Null(guard.Check($"delta {i,4}: {new string((char)('a' + i % 26), 48)}\n"));
    }

    [Fact]
    public void RepetitionPausedByNewContent_ResetsRun()
    {
        var guard = new RepetitionGuard(3);
        const string sentence = "In the **.irl** directory, there is one document: ";
        Assert.Null(guard.Check(sentence));
        Assert.Null(guard.Check(sentence));
        Assert.Null(guard.Check(sentence));
        Assert.Null(guard.Check("actually here is the file entry\n"));
        Assert.Null(guard.Check(sentence));
        Assert.Null(guard.Check(sentence));
    }

    [Fact]
    public async Task RepetitiveGeneration_AbortsTheAgentTurn()
    {
        // The provider streams the same opening sentence six times in a row
        // (the reported repetitive-output loop). The guard must stop the turn
        // instead of letting it complete over and over.
        var options = new LlmProviderOptions { Model = "gpt-test", BaseUrl = "http://provider.test" };
        const string sentence = "In the **.irl** directory, there is one document: ";
        var stream = string.Concat(Enumerable.Repeat($"data: {{\"choices\":[{{\"delta\":{{\"content\":{Noah.Sdk.Json.NoahJson.Serialize(sentence)}}}}}]}}\n", 6)
            .Concat(new[] { "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" }));

        await using var agent = new AgentBuilder
        {
            WorkingDirectory = Directory.GetCurrentDirectory(),
            LlmClient = new ChatCompletionsClient(options, new HttpClient(new FakeHttpHandler(stream))),
            Options = options,
            PreferSummarizingCompactor = false,
            SessionFilePath = null,
        }.Build();

        var response = await agent.SendAsync("list documents", CancellationToken.None);

        Assert.False(response.Ok);
        Assert.Contains("repetitive generation", response.Error);
    }
}
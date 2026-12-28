using Noah.Cli;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public sealed class DebugModeTests
{
    [Fact]
    public async Task RepeatedRunsBranchFromSameConversationBaseline()
    {
        var llm = new FakeLlm();
        llm.Enqueue(ChatMessage.Assistant("first answer"));
        llm.Enqueue(ChatMessage.Assistant("second answer"));
        await using var agent = TestAgentFactory.Create(llm);
        var output = new StringWriter();

        var exitCode = await DebugMode.RunAsync(
            agent, "repeat this", 2, output, ct: CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, llm.Requests.Count);
        Assert.All(llm.Requests, request =>
            Assert.Contains(request.Messages, message =>
                message.Role == MessageRole.User && message.Content == "repeat this"));
        Assert.DoesNotContain(llm.Requests[1].Messages, message => message.Content == "first answer");
        Assert.Equal(3, agent.Tree.NodeCount);
        Assert.Equal(2, Count(output.ToString(), "\"kind\":\"debugrunstart\""));
        Assert.Equal(2, Count(output.ToString(), "\"kind\":\"debugrunend\""));
    }

    private static int Count(string value, string fragment)
        => (value.Length - value.Replace(fragment, string.Empty, StringComparison.Ordinal).Length) / fragment.Length;
}

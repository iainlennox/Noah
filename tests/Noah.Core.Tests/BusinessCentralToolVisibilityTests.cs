using Noah.Cli;
using Noah.Core.Engine;
using Noah.Extensions.Builtin;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Extensions;
using Noah.Sdk.Models;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

public sealed class BusinessCentralToolVisibilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-visible-{Guid.NewGuid():N}");
    private readonly FakeLlm _llm = new();

    public BusinessCentralToolVisibilityTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Agent CreateAgent()
    {
        var agent = TestAgentFactory.Create(_llm, _directory);
        var context = new ExtensionContext
        {
            Tools = agent.Tools,
            Hooks = agent.Hooks,
            UserInterface = agent.Services.Get<IUserInterface>(),
            Services = agent.Services,
            WorkingDirectory = _directory,
        };
        new BuiltinExtension().Initialize(context);
        new BusinessCentralExtension().Initialize(context);
        BusinessCentralToolVisibility.Attach(agent);
        return agent;
    }

    private static bool Offered(Agent agent) => agent.Tools.Schemas.Any(schema => schema.Name.StartsWith("al_"));

    [Fact]
    public async Task OtherProjects_AreNotOfferedTheTools_UntilTheSkillIsLoaded()
    {
        await using var agent = CreateAgent();
        Assert.False(Offered(agent));
        Assert.DoesNotContain(agent.Tools.Schemas, schema => schema.Name.StartsWith("microsoft_docs"));
        Assert.Contains(agent.Tools.Schemas, schema => schema.Name == "fs_search");
        Assert.True(agent.Tools.TryGet("al_init", out _));

        _llm.Enqueue(new ChatMessage(MessageRole.Assistant, null,
            [TestAgentFactory.Call("skill_load", """{"name":"business-central-al"}""")]));
        _llm.Enqueue(ChatMessage.Assistant("Loaded."));
        await agent.SendAsync("Create a Business Central extension", CancellationToken.None);

        Assert.DoesNotContain(_llm.Requests[0].Tools!, schema => schema.Name == "al_workflow");
        Assert.Contains(_llm.Requests[1].Tools!, schema => schema.Name == "al_workflow");
    }

    [Theory]
    [InlineData("app.json")]
    [InlineData("apps/sales/src/Order.al")]
    [InlineData(AlWorkflowTool.StatePath)]
    public async Task BusinessCentralProjects_AreOfferedTheTools(string file)
    {
        var path = Path.Combine(_directory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");

        await using var agent = CreateAgent();

        Assert.True(Offered(agent));
    }

    [Fact]
    public async Task NewConversation_HidesThemAgain()
    {
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null);
        BusinessCentralToolVisibility.Update(agent, active: true);
        Assert.True(Offered(agent));

        await app.RunSlashCommandAsync("/new", CancellationToken.None);

        Assert.False(Offered(agent));
    }
}

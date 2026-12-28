using Noah.Core.Di;
using Noah.Core.Engine;
using Noah.Core.Tools;
using Noah.Core.UI;
using Noah.Cli;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;
using System.Net;

namespace Noah.Core.Tests;

public class ModelSwitchingTests
{
    [Fact]
    public void ResolveConsult_PrefersRequestedThenConfiguredThenNonActive()
    {
        var catalog = new ModelCatalog(_ => new FakeLlm(), "duck");
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        catalog.Add("fast", new LlmProviderOptions { Model = "fast-model" });

        Assert.Equal("fast", catalog.ResolveConsult("fast", "duck"));
        Assert.Equal("duck", catalog.ResolveConsult(null, "fast"));

        var noDefault = new ModelCatalog(_ => new FakeLlm());
        noDefault.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        noDefault.Add("fast", new LlmProviderOptions { Model = "fast-model" });
        Assert.Equal("fast", noDefault.ResolveConsult(null, "duck"));
        Assert.Equal("duck", noDefault.ResolveConsult(null, "fast"));
    }

    [Fact]
    public void ConsultantSummary_ShowsProfileNameAndUnderlyingModel()
    {
        var profiles = new[]
        {
            new ModelProfileInfo("duck", "gemini-3.5-flash", false),
        };

        Assert.Equal("duck (gemini-3.5-flash)", TuiApp.ConsultantSummary("duck", profiles));
        Assert.Equal("missing", TuiApp.ConsultantSummary("missing", profiles));
        Assert.Null(TuiApp.ConsultantSummary(null, profiles));
    }

    [Fact]
    public void Client_IsCachedPerProfile()
    {
        var calls = 0;
        var catalog = new ModelCatalog(_ => { calls++; return new FakeLlm(); });
        catalog.Add("a", new LlmProviderOptions { Model = "a" });

        Assert.Same(catalog.Client("a"), catalog.Client("a"));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SetModel_ProfileSwapsClientOptionsAndTools()
    {
        var primary = new FakeLlm();
        var duck = new FakeLlm();
        var options = new LlmProviderOptions { Model = "primary-model", MaxTokens = 256 };
        var catalog = new ModelCatalog(o => o.Model == "duck-model" ? duck : primary, "duck");
        catalog.Add("duck", options with { Model = "duck-model" });

        await using var agent = new AgentBuilder
        {
            WorkingDirectory = Directory.GetCurrentDirectory(),
            LlmClient = primary,
            Options = options,
            ModelCatalog = catalog,
            PreferSummarizingCompactor = false,
            SessionFilePath = null,
        }.Build();

        agent.SetModel("duck");

        Assert.Equal("duck-model", agent.Model);
        Assert.Equal("duck", agent.ActiveProfile);
        Assert.Same(duck, agent.Llm);
        Assert.Contains(agent.ModelProfiles, p => p.Name == "duck" && p.Active);
        var names = agent.Tools.Schemas.Select(t => t.Name).ToList();
        Assert.Contains("consult_model", names);
        Assert.Contains("switch_model", names);

        duck.Enqueue(ChatMessage.Assistant("from duck"));
        var response = await agent.SendAsync("hi", CancellationToken.None);

        Assert.Equal("from duck", response.Text);
        Assert.Single(duck.Requests);
        Assert.Empty(primary.Requests);
    }

    [Fact]
    public async Task ConsultModelTool_ReturnsConsultantReplyWithoutTools()
    {
        var consultant = new FakeLlm();
        consultant.Enqueue(ChatMessage.Assistant("looks risky"));
        var catalog = new ModelCatalog(_ => consultant, "duck");
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        var tool = new ConsultModelTool(catalog, () => null, new ConsultRoleRegistry());

        var result = await tool.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"prompt":"review this plan"}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("looks risky", result.ToText());
        Assert.Contains("duck", result.ToText());
        Assert.Empty(Assert.Single(consultant.Requests).Tools);
    }

    [Fact]
    public async Task ConsultModelTool_FallsBackToActiveModelOnTransientProviderFailure()
    {
        var consultant = new FakeLlm();
        consultant.EnqueueException(new LlmProviderException(HttpStatusCode.ServiceUnavailable, "high demand"));
        var active = new FakeLlm();
        active.Enqueue(ChatMessage.Assistant("fallback review"));
        var consultantOptions = new LlmProviderOptions { Model = "duck-model" };
        var activeOptions = new LlmProviderOptions { Model = "primary-model" };
        var catalog = new ModelCatalog(_ => consultant, "duck");
        catalog.Add("duck", consultantOptions);
        var tool = new ConsultModelTool(
            catalog,
            () => null,
            new ConsultRoleRegistry(),
            () => active,
            () => activeOptions);

        var result = await tool.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"prompt":"review this plan"}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("returned HTTP 503", result.ToText());
        Assert.Contains("fell back to active model (primary-model)", result.ToText());
        Assert.Contains("fallback review", result.ToText());
        Assert.Single(consultant.Requests);
        Assert.Single(active.Requests);
        Assert.Equal("primary-model", active.Requests[0].Options.Model);
        Assert.Empty(active.Requests[0].Tools);
    }

    [Fact]
    public async Task ConsultModelTool_DoesNotFallBackOnAuthenticationFailure()
    {
        var consultant = new FakeLlm();
        consultant.EnqueueException(new LlmProviderException(HttpStatusCode.Unauthorized, "bad key"));
        var active = new FakeLlm();
        var catalog = new ModelCatalog(_ => consultant, "duck");
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        var tool = new ConsultModelTool(
            catalog,
            () => null,
            new ConsultRoleRegistry(),
            () => active,
            () => new LlmProviderOptions { Model = "primary-model" });

        var exception = await Assert.ThrowsAsync<LlmProviderException>(() => tool.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"prompt":"review this plan"}"""),
            CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Empty(active.Requests);
    }

    [Fact]
    public async Task ConsultModelTool_UsesNamedRolePrompt()
    {
        var consultant = new FakeLlm();
        consultant.Enqueue(ChatMessage.Assistant("ok"));
        var catalog = new ModelCatalog(_ => consultant, "duck");
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        var roles = new ConsultRoleRegistry();
        roles.Register("spec-review", "SPEC REVIEW LENS");
        var tool = new ConsultModelTool(catalog, () => null, roles);

        var result = await tool.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"prompt":"the plan","role":"spec-review"}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("[spec-review]", result.ToText());
        var request = Assert.Single(consultant.Requests);
        Assert.Equal("SPEC REVIEW LENS", request.Messages[0].Content);
    }

    [Fact]
    public async Task ConsultModelTool_RejectsUnknownRole()
    {
        var catalog = new ModelCatalog(_ => new FakeLlm(), "duck");
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        var tool = new ConsultModelTool(catalog, () => null, new ConsultRoleRegistry());

        var result = await tool.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"prompt":"the plan","role":"nope"}"""),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("review", result.ToText());
    }

    [Fact]
    public async Task ConsultModelTool_FailsWithoutConfiguredProfiles()
    {
        var catalog = new ModelCatalog(_ => new FakeLlm());
        var tool = new ConsultModelTool(catalog, () => null, new ConsultRoleRegistry());

        var result = await tool.ExecuteAsync(
            Context(), NoahJson.Parse("""{"prompt":"hello"}"""), CancellationToken.None);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task SwitchModelTool_SwitchesKnownProfileAndRejectsUnknown()
    {
        var catalog = new ModelCatalog(_ => new FakeLlm());
        catalog.Add("duck", new LlmProviderOptions { Model = "duck-model" });
        string? switched = null;
        var tool = new SwitchModelTool(catalog, name => switched = name);

        var bad = await tool.ExecuteAsync(Context(), NoahJson.Parse("""{"name":"nope"}"""), CancellationToken.None);
        Assert.True(bad.IsError);

        var ok = await tool.ExecuteAsync(Context(), NoahJson.Parse("""{"name":"duck"}"""), CancellationToken.None);

        Assert.False(ok.IsError);
        Assert.Equal("duck", switched);
    }

    private static ToolContext Context() => new()
    {
        Services = new Container(),
        UserInterface = new NullUserInterface(),
        WorkingDirectory = Directory.GetCurrentDirectory(),
    };
}

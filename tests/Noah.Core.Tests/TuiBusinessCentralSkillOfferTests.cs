using Noah.Cli;
using Noah.Core.Context;
using Noah.Core.Sessions;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public sealed class TuiBusinessCentralSkillOfferTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), $"irl-tui-bc-offer-test-{Guid.NewGuid():N}");

    public TuiBusinessCentralSkillOfferTests()
    {
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDirectory, recursive: true); } catch { }
    }

    [Fact]
    public async Task DoesNotOfferSkillOutsideBusinessCentralProject()
    {
        await using var agent = CreateAgent();
        var prompted = false;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ =>
            {
                prompted = true;
                return Task.FromResult(true);
            },
        };

        await app.OfferBusinessCentralSkillAsync(CancellationToken.None);

        Assert.False(prompted);
        Assert.Null(agent.Context.SystemOverride);
    }

    [Fact]
    public async Task OffersBundledSkillWhenAppManifestIsPresent()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "app.json"), "{}");
        await using var agent = CreateAgent();
        string? question = null;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = prompt =>
            {
                question = prompt;
                return Task.FromResult(false);
            },
        };

        await app.OfferBusinessCentralSkillAsync(CancellationToken.None);

        Assert.Contains("Business Central extension detected", question);
        Assert.Contains("business-central-al", question);
        Assert.Null(agent.Context.SystemOverride);
    }

    [Fact]
    public async Task LoadsBundledSkillWhenOfferIsAccepted()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "app.json"), "{}");
        await using var agent = CreateAgent();
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ => Task.FromResult(true),
            SelectHandler = (_, options) => Task.FromResult(options.Count - 1),
        };

        await app.OfferBusinessCentralSkillAsync(CancellationToken.None);

        Assert.Contains("### Loaded skill: business-central-al", agent.Context.SystemOverride);
        Assert.Contains("test Business Central instructions", agent.Context.SystemOverride);
    }

    [Fact]
    public async Task OffersStarterPromptsAndSubmitsSelectedPrompt()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "app.json"), "{}");
        var llm = new FakeLlm();
        await using var agent = CreateAgent(llm);
        string? question = null;
        IReadOnlyList<string>? choices = null;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ => Task.FromResult(true),
            SelectHandler = (prompt, options) =>
            {
                question = prompt;
                choices = options;
                return Task.FromResult(0);
            },
        };

        await app.OfferBusinessCentralSkillAsync(CancellationToken.None);

        Assert.Contains("existing extension", question);
        Assert.Equal("What does this extension do?", choices![0]);
        Assert.Contains(
            llm.Requests.Single().Messages,
            message => message.Role == Noah.Sdk.Models.MessageRole.User
                       && message.Content == "What does this extension do?");
    }

    [Fact]
    public async Task StartupSessionChoice_ResumesExistingConversation()
    {
        await using var agent = CreateAgent();
        agent.Tree.AppendTurn(
        [
            ChatMessage.User("What does this extension do?"),
            ChatMessage.Assistant("It validates sales orders."),
        ]);
        string? question = null;
        IReadOnlyList<string>? options = null;
        var app = new TuiApp(agent, null)
        {
            SelectHandler = (prompt, choices) =>
            {
                question = prompt;
                options = choices;
                return Task.FromResult(0);
            },
        };

        var resumed = await app.ResolveStartupSessionAsync(CancellationToken.None);

        Assert.True(resumed);
        Assert.Contains("previous conversation exists", question, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Resume previous session", options![0]);
        Assert.Contains("What does this extension do?", options[0]);
        Assert.Contains("Start a new session", options[1]);
        Assert.Equal(2, agent.Tree.Linearize().Count);
    }

    [Fact]
    public async Task StartupSessionChoice_StartsFreshAndArchivesPreviousConversation()
    {
        var sessionPath = Path.Combine(_tempDirectory, ".irl", "session.json");
        var store = new SessionFileStore(sessionPath);
        await using var agent = CreateAgent();
        agent.Tree.AppendTurn(
        [
            ChatMessage.User("Review this extension"),
            ChatMessage.Assistant("The review found one risk."),
        ]);
        var app = new TuiApp(agent, store)
        {
            SelectHandler = (_, _) => Task.FromResult(1),
        };

        var resumed = await app.ResolveStartupSessionAsync(CancellationToken.None);

        Assert.False(resumed);
        Assert.Empty(agent.Tree.Linearize());
        Assert.Empty(store.TryLoad()!.Linearize());
        var archive = Assert.Single(Directory.GetFiles(
            Path.Combine(_tempDirectory, ".irl", "sessions"), "*.json"));
        Assert.Equal(2, new SessionFileStore(archive).TryLoad()!.Linearize().Count);
    }

    [Fact]
    public async Task StartupSessionChoice_KeepsConversationWhenArchiveFails()
    {
        var blockedDirectory = Path.Combine(_tempDirectory, "blocked");
        await File.WriteAllTextAsync(blockedDirectory, "not a directory");
        var store = new SessionFileStore(Path.Combine(blockedDirectory, "session.json"));
        await using var agent = CreateAgent();
        agent.Tree.AppendTurn(
        [
            ChatMessage.User("Explain this extension"),
            ChatMessage.Assistant("It posts warehouse documents."),
        ]);
        var app = new TuiApp(agent, store)
        {
            SelectHandler = (_, _) => Task.FromResult(1),
        };

        var resumed = await app.ResolveStartupSessionAsync(CancellationToken.None);

        Assert.True(resumed);
        Assert.Equal(2, agent.Tree.Linearize().Count);
    }

    [Fact]
    public async Task ResumingConversation_DoesNotOfferAnAutomaticStarterRequest()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "app.json"), "{}");
        var llm = new FakeLlm();
        await using var agent = CreateAgent(llm);
        agent.Tree.AppendTurn(
        [
            ChatMessage.User("What does this extension do?"),
            ChatMessage.Assistant("It validates sales orders."),
        ]);
        var selections = 0;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ => Task.FromResult(true),
            SelectHandler = (_, _) =>
            {
                selections++;
                return Task.FromResult(0);
            },
        };

        await app.ResolveStartupSessionAsync(CancellationToken.None);
        await app.OfferBusinessCentralSkillAsync(CancellationToken.None);

        Assert.Equal(1, selections);
        Assert.Empty(llm.Requests);
    }

    [Fact]
    public async Task ActivateBusinessCentral_WhenDirectoryContainsIrlActivityLog_OffersProvisioning()
    {
        var irlDir = Path.Combine(_tempDirectory, ".irl");
        Directory.CreateDirectory(irlDir);
        await File.WriteAllTextAsync(Path.Combine(irlDir, "activity.log"), "log line\n");

        await using var agent = CreateAgent();
        string? confirmedQuestion = null;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = question =>
            {
                confirmedQuestion = question;
                return Task.FromResult(false);
            },
        };

        await app.ActivateBusinessCentralAsync(CancellationToken.None);

        Assert.NotNull(confirmedQuestion);
        Assert.Contains("Provision an empty Business Central extension", confirmedQuestion);
    }

    [Fact]
    public async Task ActivateBusinessCentral_WhenDirectoryContainsCustomLogFile_OffersProvisioning()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "session.log"), "log line\n");

        await using var agent = CreateAgent();
        string? confirmedQuestion = null;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = question =>
            {
                confirmedQuestion = question;
                return Task.FromResult(false);
            },
        };

        await app.ActivateBusinessCentralAsync(CancellationToken.None);

        Assert.NotNull(confirmedQuestion);
        Assert.Contains("Provision an empty Business Central extension", confirmedQuestion);
    }

    [Fact]
    public async Task ActivateBusinessCentral_WhenDirectoryContainsNonAlUserFiles_DoesNotOfferProvisioning()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "main.py"), "print('hello')\n");

        await using var agent = CreateAgent();
        var prompted = false;
        var app = new TuiApp(agent, null)
        {
            ConfirmHandler = _ =>
            {
                prompted = true;
                return Task.FromResult(false);
            },
        };

        await app.ActivateBusinessCentralAsync(CancellationToken.None);

        Assert.False(prompted);
    }

    [Fact]
    public void HasExistingUserContent_IgnoresActivityLogAndToolingMetadata()
    {
        var dir = Path.Combine(_tempDirectory, "test-content");
        Directory.CreateDirectory(Path.Combine(dir, ".irl"));
        File.WriteAllText(Path.Combine(dir, ".irl", "activity.log"), "log");
        Directory.CreateDirectory(Path.Combine(dir, ".vscode"));
        File.WriteAllText(Path.Combine(dir, ".vscode", "settings.json"), "{}");
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "");
        File.WriteAllText(Path.Combine(dir, "custom.log"), "");

        Assert.False(Noah.Extensions.BusinessCentral.AlInitTool.HasExistingUserContent(dir));

        File.WriteAllText(Path.Combine(dir, "MyFile.txt"), "hello");
        Assert.True(Noah.Extensions.BusinessCentral.AlInitTool.HasExistingUserContent(dir));
    }

    private Noah.Core.Engine.Agent CreateAgent(FakeLlm? llm = null)
    {
        var agent = TestAgentFactory.Create(llm ?? new FakeLlm(), _tempDirectory);
        var skillRoot = Path.Combine(_tempDirectory, "skills");
        var skillDirectory = Path.Combine(skillRoot, "business-central-al");
        Directory.CreateDirectory(skillDirectory);
        File.WriteAllText(
            Path.Combine(skillDirectory, "SKILL.md"),
            "---\ndescription: Test Business Central skill.\n---\n\ntest Business Central instructions");
        agent.Skills.Add(new FileSystemSkillProvider(skillRoot));
        return agent;
    }
}

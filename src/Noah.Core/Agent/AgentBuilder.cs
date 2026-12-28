using Noah.Core.Context;
using Noah.Core.Di;
using Noah.Core.Extensions;
using Noah.Core.Hooks;
using Noah.Core.Sessions;
using Noah.Core.Tools;
using Noah.Core.UI;
using Noah.Sdk.Context;
using Noah.Sdk.Extensions;
using Noah.Sdk.LLM;
using Noah.Sdk.UI;

namespace Noah.Core.Engine;

/// <summary>
/// Composes the harness from its primitives into a working <see cref="Agent"/>.
/// SDK consumers and the CLI both build through here.
/// </summary>
public sealed class AgentBuilder
{
    public string WorkingDirectory { get; set; } = Environment.CurrentDirectory;

    public required ILLMClient LlmClient { get; set; }

    public required LlmProviderOptions Options { get; set; }

    /// <summary>
    /// Optional named model profiles. When present, the agent exposes
    /// <c>consult_model</c>/<c>switch_model</c> and can switch providers at runtime.
    /// </summary>
    public ModelCatalog? ModelCatalog { get; set; }

    public IUserInterface? UserInterface { get; set; }

    public string? SkillRoot { get; set; }

    public IReadOnlyList<string> AdditionalSkillRoots { get; set; } = Array.Empty<string>();

    public string? SessionFilePath { get; set; }

    public long ContextWindowTokens { get; set; } = 128_000;

    public int MaxIterations { get; set; } = 80;

    public IReadOnlyList<string> ExtensionDirectories { get; set; } = Array.Empty<string>();

    public bool PreferSummarizingCompactor { get; set; } = true;

    /// <summary>
    /// When false, tool schemas are withheld from the model entirely — useful
    /// for local models whose tool calling is unreliable (advice-only mode).
    /// Tools remain registered and usable via hooks/scripts.
    /// </summary>
    public bool ExposeTools { get; set; } = true;

    /// <summary>Optional callback after the session starts (e.g. script loading).</summary>
    public Func<Agent, CancellationToken, Task>? OnStarted { get; set; }

    public Agent Build()
    {
        var container = new Container();
        container.RegisterInstance(container);

        var tools = new ToolRegistry();
        container.RegisterInstance(tools);

        var hooks = new HookCollection();
        container.RegisterInstance(hooks);

        var ui = UserInterface ?? new NullUserInterface();
        container.RegisterInstance<IUserInterface>(ui);

        var project = ProjectInstructionLoader.Load(WorkingDirectory);
        var skills = new SkillRegistry();
        if (SkillRoot is not null) skills.Add(new FileSystemSkillProvider(SkillRoot));
        foreach (var root in AdditionalSkillRoots)
            skills.Add(new FileSystemSkillProvider(root));
        container.RegisterInstance(skills);

        var context = new ContextEngine(project, skills)
        {
            ContextWindowTokens = ContextWindowTokens,
            SystemOverride = Options.SystemPrompt,
        };
        container.RegisterInstance(context);
        container.RegisterInstance<IContextWindowControl>(context);

        Agent? agent = null;
        if (PreferSummarizingCompactor)
            context.AddCompactor(new SummarizingCompactor(LlmClient, Options, TransientRetry.DefaultDelays)
            {
                ActiveClient = () => agent?.Llm ?? LlmClient,
            });
        context.AddCompactor(new TruncationCompactor());

        var store = SessionFilePath is null ? null : new SessionFileStore(SessionFilePath);
        var tree = store?.TryLoad() ?? new SessionTree();
        container.RegisterInstance(tree);

        container.RegisterInstance(LlmClient);
        container.RegisterInstance(Options);
        if (ModelCatalog is not null) container.RegisterInstance(ModelCatalog);

        agent = new Agent(container, WorkingDirectory, Options)
            {
                ExposeTools = ExposeTools,
                MaxIterations = MaxIterations,
                DamagedSessionPath = store?.DamagedCopyPath,
            };

        // Assembly extensions.
        if (ExtensionDirectories is { Count: > 0 })
        {
            var host = new ExtensionHost();
            container.RegisterInstance(host);
            var extensionContext = new ExtensionContext
            {
                Tools = tools,
                Hooks = hooks,
                UserInterface = ui,
                Services = container,
                WorkingDirectory = WorkingDirectory,
            };
            foreach (var dir in ExtensionDirectories)
                host.LoadDirectory(dir, extensionContext);
        }

        agent.StartSession();
        return agent;
    }
}

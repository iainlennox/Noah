using Noah.Core.Engine;
using Noah.Core.Context;
using Noah.Core.Diagnostics;
using Noah.Core.Rpc;
using Noah.Core.Sessions;
using Noah.Core.UI;
using Noah.Extensions.Builtin;
using Noah.Extensions.BusinessCentral;
using Noah.LLM;
using Noah.Sdk.Extensions;
using Noah.Sdk.LLM;
using Noah.Sdk.UI;
using Noah.Scripting;

namespace Noah.Cli;

public static class Program
{
    public const string Version = "0.1.0";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        WindowsConsole.EnableVirtualTerminalProcessing();
        try
        {
            var cli = CliOptions.Parse(args);

            if (cli.Help) { PrintHelp(); return 0; }
            if (cli.Version) { Console.WriteLine($"noah {Version}"); return 0; }

            var launchDirectory = Environment.CurrentDirectory;
            var cwd = Path.GetFullPath(cli.Cwd ?? launchDirectory);
            cli.Prompt = cli.ResolvePrompt(launchDirectory);
            var requestedMode = cli.Mode.ToLowerInvariant();
            if (requestedMode == "debug" && cli.DebugBusinessCentral && cli.Prompt is null)
            {
                cli.PromptFile = "business-central-e2e";
                cli.Prompt = cli.ResolvePrompt(launchDirectory);
            }
            if (requestedMode == "debug")
            {
                if (string.IsNullOrWhiteSpace(cli.Prompt))
                    throw new ArgumentException("Debug mode requires --prompt or --prompt-file.");
                cli.LogPath ??= Path.Combine(".noah", "debug.jsonl");
            }

            // Implicit project config: .noah/config.json from the working directory, falling
            // back to the legacy .irl/config.json or user-level ~/.noah (or ~/.irl).
            if (cli.ConfigPath is null)
            {
                var projectConfig = Path.Combine(cwd, ".noah", "config.json");
                if (!File.Exists(projectConfig))
                {
                    var legacyConfig = Path.Combine(cwd, ".irl", "config.json");
                    if (File.Exists(legacyConfig)) projectConfig = legacyConfig;
                }

                if (File.Exists(projectConfig))
                {
                    cli.ConfigPath = projectConfig;
                }
                else
                {
                    var userConfig = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".noah", "config.json");
                    if (!File.Exists(userConfig))
                    {
                        var legacyUserConfig = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            ".irl", "config.json");
                        if (File.Exists(legacyUserConfig)) userConfig = legacyUserConfig;
                    }
                    if (File.Exists(userConfig)) cli.ConfigPath = userConfig;
                }
            }

            var modelProfiles = cli.ResolveModelProfiles();
            var catalog = new ModelCatalog(o => LlmClientFactory.Create(o), modelProfiles.ConsultModel);
            foreach (var (name, options) in modelProfiles.Profiles) catalog.Add(name, options);

            // `--model <name>` selects a configured profile when it matches one.
            var startProfile = catalog.Contains(cli.Model) ? cli.Model : null;
            var providerOptions = startProfile is null ? modelProfiles.Default : catalog.Options(startProfile)!;

            var businessCentralProfiles = BusinessCentralProfileLoader.Load(cli.ConfigPath);
            var businessCentralAuthoring = BusinessCentralProfileLoader.LoadAuthoring(cli.ConfigPath);
            var businessCentralGit = BusinessCentralProfileLoader.LoadGit(cli.ConfigPath);
            var businessCentralTasks = BusinessCentralProfileLoader.LoadTasks(cli.ConfigPath);
            if (string.IsNullOrWhiteSpace(providerOptions.Model) && !cli.ListTools)
            {
                Console.Error.WriteLine("No model configured. Pass --model <name> or set the NOAH_MODEL (or IRL_MODEL) environment variable.");
                return 2;
            }

            var llm = startProfile is null
                ? LlmClientFactory.Create(providerOptions)
                : catalog.Client(startProfile)!;
            var sessionPath = cli.TreePath ?? (
                File.Exists(Path.Combine(cwd, ".noah", "session.json"))
                    ? Path.Combine(cwd, ".noah", "session.json")
                    : File.Exists(Path.Combine(cwd, ".irl", "session.json"))
                        ? Path.Combine(cwd, ".irl", "session.json")
                        : Path.Combine(cwd, ".noah", "session.json"));

            var ui = CreateUserInterface(cli, requestedMode);

            var builder = new AgentBuilder
            {
                WorkingDirectory = cwd,
                LlmClient = llm,
                Options = providerOptions,
                ModelCatalog = catalog,
                UserInterface = ui,
                SkillRoot = cli.SkillRoot ?? FileSystemSkillProvider.DefaultRoot(cwd),
                AdditionalSkillRoots = [Path.Combine(AppContext.BaseDirectory, "skills")],
                SessionFilePath = sessionPath,
                ContextWindowTokens = cli.ResolveContextWindowTokens(),
                MaxIterations = cli.ResolveMaxIterations(),
                ExtensionDirectories = cli.ExtensionDirectories,
                ExposeTools = !cli.NoTools && cli.ConfigToolsEnabled(),
            };

            var agent = builder.Build();
            agent.Services.RegisterInstance(businessCentralAuthoring);
            agent.Services.RegisterInstance(businessCentralGit);
            agent.Services.RegisterInstance(businessCentralTasks);
            if (startProfile is not null) agent.SetModel(startProfile);
            agent.DebugStreaming = cli.DebugProvider || requestedMode == "debug";
            ActivityLogger? activityLogger = null;
            if (cli.ResolveLogPath(cwd) is { } logPath)
            {
                activityLogger = ActivityLogger.Attach(agent, logPath);
                agent.Services.RegisterInstance(activityLogger);
            }
            var store = new SessionFileStore(sessionPath);
            var extensionContext = new ExtensionContext
            {
                Tools = agent.Tools,
                Hooks = agent.Hooks,
                UserInterface = ui,
                Services = agent.Services,
                WorkingDirectory = cwd,
            };

            // Ship the bundled extension and any script extensions.
            new BuiltinExtension().Initialize(extensionContext);
            new BusinessCentralExtension().Initialize(extensionContext);
            foreach (var dir in cli.ScriptDirectories)
                await new ScriptLoader().LoadDirectoryAsync(dir, extensionContext).ConfigureAwait(false);

            // Ralph and the Business Central debug run always work on an AL project.
            if (requestedMode != "ralph" && !cli.DebugBusinessCentral)
                BusinessCentralToolVisibility.Attach(agent);

            if (requestedMode == "debug" && cli.DebugBusinessCentral && !cli.ListTools)
            {
                await BusinessCentralDebugBootstrap.PrepareAsync(
                    agent,
                    businessCentralAuthoring,
                    businessCentralProfiles,
                    cli.DebugBusinessCentralProfile,
                    cli.DebugBusinessCentralApplication,
                    Console.Out,
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (cli.ListTools)
            {
                foreach (var tool in agent.Tools.All)
                    Console.WriteLine($"{tool.Schema.Name}\t{tool.Schema.Description}");
                return 0;
            }

            var mode = cli.Mode.ToLowerInvariant();
            try
            {
                switch (mode)
                {
                    case "json":
                        return await JsonMode.RunAsync(agent, cli.Prompt, Console.Out, store).ConfigureAwait(false);

                    case "rpc":
                        var server = new RpcServer(Console.In, Console.Out, agent, store, Version);
                        await server.RunAsync(CancellationToken.None).ConfigureAwait(false);
                        return 0;

                    case "ralph":
                        return await RalphMode.RunAsync(
                            agent,
                            store,
                            businessCentralAuthoring,
                            cli.Prompt,
                            cli.RalphIterations,
                            cli.RalphMaxNoProgress,
                            Console.Out,
                            CancellationToken.None).ConfigureAwait(false);

                    case "debug":
                        return await DebugMode.RunAsync(
                            agent,
                            cli.Prompt!,
                            cli.DebugRuns,
                            Console.Out,
                            store,
                            CancellationToken.None).ConfigureAwait(false);

                    default:
                        var tui = new TuiApp(agent, store, businessCentralProfiles);
                        try
                        {
                            await tui.RunAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (TuiExitException)
                        {
                            // graceful /exit
                        }
                        return 0;
                }
            }
            finally
            {
                activityLogger?.Dispose();
                await agent.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine("Run noah --help for usage.");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
            noah — minimal Business Central AL agent harness {Version}

            Usage:
              noah [mode] [options]
              noah -p "<prompt>" --mode json        one-shot, emit JSONL events
              noah debug --prompt-file <file.md>    repeatable JSONL diagnostic run
              noah --mode rpc < app.json            JSON-RPC 2.0 over stdio

            Modes:
              tui      interactive terminal UI (default)
              json     non-interactive JSONL event stream on stdout
              rpc      JSON-RPC 2.0 over stdin/stdout for embedding
              ralph    bounded Business Central workflow continuation loop
              debug    repeat a prompt with provider diagnostics and activity logging

            Options:
              -p, --prompt <text>       send a one-shot prompt
              --prompt-file <file.md>   load a prompt relative to the launch directory;
                                        bundled prompt names are also supported
              --mode <tui|json|rpc|ralph|debug>
              --debug-runs <int>        repeat count in debug mode (default: 1)
              --debug-business-central preload Business Central posture, use the bundled
                                        E2E prompt by default, and launch VS Code with
                                        workspace trust disabled for this editor session
              --debug-bc-profile <name> saved BC profile selector (default: Contoso)
              --debug-bc-application <version>
                                        fallback when the profile has no application
                                        version (default: 28.2.0.0)
              --provider <openai-compatible|azure|anthropic|gemini|ollama>
              --model <name>            model id (or NOAH_MODEL / IRL_MODEL)
              --base-url <url>          provider endpoint (or NOAH_BASE_URL / IRL_BASE_URL)
              --api-key <key>           API key (or NOAH_API_KEY / IRL_API_KEY)
              --azure-deployment <name> deployment name for Azure
              --azure-api-version <ver>
              --consult-model <name>    default model profile for consult_model
              --temperature <float>     sampling temperature
              --max-tokens <int>        maximum output tokens
              --max-auto-output-tokens <int>
                                        retry ceiling for empty truncated replies
              --max-output-retries <int>
                                        automatic empty-truncation retries (default: 2)
              --max-iterations <int>    maximum model/tool round-trips per turn
              --ralph-iterations <int>  maximum fresh Ralph turns (default: 10)
              --ralph-max-no-progress <int>
                                        stop after unchanged iterations (default: 2)
              --timeout <seconds>       provider timeout
              --context-window <tokens> token window for compaction
              --context-limit <tokens>  model's hard limit; workflows cannot exceed it
              --config <path.json>      JSON configuration file
              --extensions <dir>        load IExtension assemblies from a dir (repeatable)
              --scripts <dir>           load .csx script extensions from a dir (repeatable)
              --header <name:value>     extra HTTP header for provider requests (repeatable)
              --skill-root <dir>        skills directory (default <cwd>/.noah/skills)
              --tree <path>             session tree file (default <cwd>/.noah/session.json)
              --cwd <dir>               working directory
              --list-tools              print the registered tool catalog and exit
              --no-tools                withhold tool schemas from the model (advice-only;
                                        for models with unreliable tool calling)
              --debug-provider          surface raw provider stream chunks and per-turn
                                        finish_reason/token stats as events (diagnostics)
              --log [path]              log harness activity, tool calls and results
                                        (default: <cwd>/.noah/activity.log; .jsonl supported)
              --log-file <path>         alias for --log <path>
              -h, --help                show this help
              -v, --version             print the version

            Environment: NOAH_API_KEY, NOAH_MODEL, NOAH_BASE_URL (or legacy IRL_*)
            """);
    }

    internal static IUserInterface CreateUserInterface(CliOptions cli, string requestedMode)
        => requestedMode is "tui" or "ralph"
            || (requestedMode == "debug" && cli.DebugBusinessCentral)
            ? new SpectreUserInterface()
            : new NullUserInterface();
}

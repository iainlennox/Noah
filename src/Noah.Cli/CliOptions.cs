using System.Text.Json;
using Noah.Sdk.LLM;

namespace Noah.Cli;

/// <summary>
/// The default provider options plus any named model profiles declared under
/// the config file's <c>models</c> map, and the preferred consultant profile.
/// </summary>
public sealed record ModelProfileSet(
    LlmProviderOptions Default,
    IReadOnlyDictionary<string, LlmProviderOptions> Profiles,
    string? ConsultModel);

public sealed class CliOptions
{
    public string Mode { get; set; } = "tui";
    public string? Prompt { get; set; }
    public string? PromptFile { get; set; }
    public int DebugRuns { get; set; } = 1;
    public bool DebugBusinessCentral { get; set; }
    public string DebugBusinessCentralProfile { get; set; } = "Contoso";
    public string DebugBusinessCentralApplication { get; set; } = "28.2.0.0";
    public string? ConfigPath { get; set; }
    public string Provider { get; set; } = "openai-compatible";
    public string? Model { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? AzureDeployment { get; set; }
    public string? AzureApiVersion { get; set; }
    public string? ConsultModel { get; set; }
    public double? Temperature { get; set; }
    // Null means "not supplied on the command line". Keeping this distinct
    // from the 4096 fallback lets a config file participate in option layering.
    public int? MaxTokens { get; set; }
    public int? MaxAutoOutputTokens { get; set; }
    public int? MaxOutputRetries { get; set; }
    public int? MaxIterations { get; set; }
    public int RalphIterations { get; set; } = 10;
    public int RalphMaxNoProgress { get; set; } = 2;
    // Null means "not supplied on the command line", so the config file can apply.
    public int? TimeoutSeconds { get; set; }
    public long? ContextWindowTokens { get; set; }
    public long? ContextLimitTokens { get; set; }
    public List<string> ExtensionDirectories { get; } = new();
    public List<string> ScriptDirectories { get; } = new();
    public List<string> Headers { get; } = new();
    public string? TreePath { get; set; }
    public string? Cwd { get; set; }
    public string? SkillRoot { get; set; }
    public bool ListTools { get; set; }
    public bool NoTools { get; set; }
    public bool DebugProvider { get; set; }
    public string? LogPath { get; set; }
    public bool Help { get; set; }
    public bool Version { get; set; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        var idx = 0;
        while (idx < args.Length)
        {
            var token = args[idx];
            if (token.StartsWith('-'))
            {
                switch (token.TrimStart('-'))
                {
                    case "p":
                    case "prompt": options.Prompt = Next(args, ref idx); break;
                    case "prompt-file": options.PromptFile = Next(args, ref idx); break;
                    case "debug-runs": options.DebugRuns = PositiveInt(Next(args, ref idx), token); break;
                    case "debug-business-central": options.DebugBusinessCentral = true; break;
                    case "debug-bc-profile":
                        options.DebugBusinessCentral = true;
                        options.DebugBusinessCentralProfile = Next(args, ref idx);
                        break;
                    case "debug-bc-application": options.DebugBusinessCentralApplication = Next(args, ref idx); break;
                    case "mode": options.Mode = Next(args, ref idx); break;
                    case "provider": options.Provider = Next(args, ref idx); break;
                    case "model": options.Model = Next(args, ref idx); break;
                    case "base-url": options.BaseUrl = Next(args, ref idx); break;
                    case "api-key": options.ApiKey = Next(args, ref idx); break;
                    case "azure-deployment": options.AzureDeployment = Next(args, ref idx); break;
                    case "azure-api-version": options.AzureApiVersion = Next(args, ref idx); break;
                    case "consult-model": options.ConsultModel = Next(args, ref idx); break;
                    case "temperature": options.Temperature = double.TryParse(Next(args, ref idx), out var t) ? t : null; break;
                    case "max-tokens": options.MaxTokens = int.TryParse(Next(args, ref idx), out var m) ? m : null; break;
                    case "max-auto-output-tokens": options.MaxAutoOutputTokens = NonNegativeInt(Next(args, ref idx), token); break;
                    case "max-output-retries": options.MaxOutputRetries = NonNegativeInt(Next(args, ref idx), token); break;
                    case "max-iterations": options.MaxIterations = int.TryParse(Next(args, ref idx), out var iterations) ? iterations : null; break;
                    case "ralph-iterations": options.RalphIterations = PositiveInt(Next(args, ref idx), token); break;
                    case "ralph-max-no-progress": options.RalphMaxNoProgress = PositiveInt(Next(args, ref idx), token); break;
                    case "timeout": options.TimeoutSeconds = int.TryParse(Next(args, ref idx), out var s) ? s : options.TimeoutSeconds; break;
                    case "context-window": options.ContextWindowTokens = long.TryParse(Next(args, ref idx), out var c) ? c : null; break;
                    case "context-limit": options.ContextLimitTokens = PositiveInt(Next(args, ref idx), token); break;
                    case "extensions": options.ExtensionDirectories.Add(Next(args, ref idx)); break;
                    case "scripts": options.ScriptDirectories.Add(Next(args, ref idx)); break;
                    case "header": options.Headers.Add(Next(args, ref idx)); break;
                    case "tree": options.TreePath = Next(args, ref idx); break;
                    case "cwd": options.Cwd = Next(args, ref idx); break;
                    case "skill-root": options.SkillRoot = Next(args, ref idx); break;
                    case "config": options.ConfigPath = Next(args, ref idx); break;
                    case "list-tools": options.ListTools = true; break;
                    case "no-tools": options.NoTools = true; break;
                    case "debug-provider": options.DebugProvider = true; break;
                    case "log":
                        if (idx + 1 < args.Length && !args[idx + 1].StartsWith('-'))
                            options.LogPath = Next(args, ref idx);
                        else
                            options.LogPath = "default";
                        break;
                    case "log-file": options.LogPath = Next(args, ref idx); break;
                    case "h":
                    case "help": options.Help = true; break;
                    case "v":
                    case "version": options.Version = true; break;
                    default: throw new ArgumentException($"Unknown option '{token}'.");
                }
            }
            else if (idx == 0)
            {
                // Legacy positional mode.
                options.Mode = token.ToLowerInvariant();
            }
            else
            {
                throw new ArgumentException($"Unexpected argument '{token}'.");
            }
            idx++;
        }

        if (!new[] { "tui", "json", "rpc", "ralph", "debug" }.Contains(options.Mode.ToLowerInvariant(), StringComparer.Ordinal))
            throw new ArgumentException($"Unknown mode '{options.Mode}'. Expected tui, json, rpc, ralph or debug.");

        if (options.Prompt is not null && options.PromptFile is not null)
            throw new ArgumentException("Use either --prompt or --prompt-file, not both.");
        if (options.DebugBusinessCentral && !options.Mode.Equals("debug", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--debug-business-central can only be used in debug mode.");

        return options;
    }

    public string? ResolvePrompt(string launchDirectory, string? applicationDirectory = null)
    {
        if (PromptFile is null) return Prompt;

        var candidates = new List<string>();
        if (Path.IsPathRooted(PromptFile))
        {
            candidates.Add(PromptFile);
        }
        else
        {
            candidates.Add(Path.Combine(launchDirectory, PromptFile));
            var bundledDirectory = Path.Combine(applicationDirectory ?? AppContext.BaseDirectory, "prompts");
            candidates.Add(Path.Combine(bundledDirectory, PromptFile));
            if (!Path.HasExtension(PromptFile))
                candidates.Add(Path.Combine(bundledDirectory, PromptFile + ".md"));
        }

        var path = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists)
            ?? throw new ArgumentException($"Prompt file '{PromptFile}' was not found.");
        var prompt = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException($"Prompt file '{path}' is empty.");
        return prompt;
    }

    private static string Next(string[] args, ref int idx)
    {
        if (idx + 1 >= args.Length)
            throw new ArgumentException($"Missing value after '{args[idx]}'.");
        return args[++idx];
    }

    private static int PositiveInt(string value, string option)
        => int.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"'{option}' requires a positive integer.");

    private static int NonNegativeInt(string value, string option)
        => int.TryParse(value, out var parsed) && parsed >= 0
            ? parsed
            : throw new ArgumentException($"'{option}' requires a non-negative integer.");

    public LlmProviderOptions ResolveProviderOptions()
    {
        var kind = Provider.ToLowerInvariant() switch
        {
            "azure" or "azureopenai" => LlmProviderKind.AzureOpenAI,
            "anthropic" or "claude" => LlmProviderKind.Anthropic,
            "gemini" or "google" => LlmProviderKind.Gemini,
            "ollama" => LlmProviderKind.Ollama,
            _ => LlmProviderKind.OpenAICompatible,
        };

        string? model = Model;
        var apiKey = ApiKey
            ?? Environment.GetEnvironmentVariable("NOAH_API_KEY")
            ?? Environment.GetEnvironmentVariable("IRL_API_KEY");
        string? baseUrl = BaseUrl;
        string? deployment = AzureDeployment;
        string? apiVersion = AzureApiVersion;
        double? temperature = Temperature;
        int? maxTokens = MaxTokens;
        int? maxAutoOutputTokens = MaxAutoOutputTokens;
        int? maxOutputRetries = MaxOutputRetries;
        long? contextLimit = ContextLimitTokens;
        int? timeoutSeconds = TimeoutSeconds;
        string? systemPrompt = null;
        IReadOnlyDictionary<string, JsonElement>? extraBody = null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Config file layering: default < config < env < flags.
        if (ConfigPath is not null && File.Exists(ConfigPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            var root = doc.RootElement;
            kind = ReadKind(root, "provider", kind);
            model ??= ReadString(root, "model");
            baseUrl ??= ReadString(root, "baseUrl");
            apiVersion ??= ReadString(root, "azureApiVersion") ?? ReadString(root, "apiVersion");
            deployment ??= ReadString(root, "azureDeployment") ?? ReadString(root, "deployment");
            if (root.TryGetProperty("apiKeyEnv", out var envProp))
            {
                var envName = envProp.GetString();
                apiKey ??= (envName is not null ? Environment.GetEnvironmentVariable(envName) : null)
                    ?? Environment.GetEnvironmentVariable("NOAH_API_KEY")
                    ?? Environment.GetEnvironmentVariable("IRL_API_KEY");
            }
            temperature ??= ReadDouble(root, "temperature");
            maxTokens ??= ReadInt(root, "maxTokens");
            maxAutoOutputTokens ??= ReadInt(root, "maxAutoOutputTokens");
            maxOutputRetries ??= ReadInt(root, "maxOutputRetries");
            contextLimit ??= ReadInt(root, "contextLimit");
            timeoutSeconds ??= ReadInt(root, "timeoutSeconds");
            systemPrompt ??= ReadString(root, "systemPrompt");
            ReadHeaders(root, headers);
            extraBody = ReadExtraBody(root);
        }

        // Environment fallbacks.
        model ??= Environment.GetEnvironmentVariable("NOAH_MODEL")
            ?? Environment.GetEnvironmentVariable("IRL_MODEL");
        baseUrl ??= Environment.GetEnvironmentVariable("NOAH_BASE_URL")
            ?? Environment.GetEnvironmentVariable("IRL_BASE_URL");

        // CLI headers win over config headers.
        foreach (var header in Headers)
        {
            var separator = header.IndexOfAny(new[] { ':', '=' });
            if (separator <= 0) continue;
            var name = header[..separator].Trim();
            var value = header[(separator + 1)..].Trim();
            if (name.Length > 0) headers[name] = value;
        }

        // OpenCode Go (and compatible gateways) require a stable session id to
        // route requests; supply one unless the user set it explicitly.
        if (baseUrl?.Contains("opencode.ai", StringComparison.OrdinalIgnoreCase) == true
            && !headers.ContainsKey("x-opencode-session"))
        {
            headers["x-opencode-session"] = Guid.NewGuid().ToString("N");
        }

        return new LlmProviderOptions
        {
            Headers = headers.Count > 0 ? headers : null,
            ExtraBody = extraBody,
            Kind = kind,
            Model = model ?? string.Empty,
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            AzureDeployment = deployment ?? model,
            AzureApiVersion = apiVersion,
            Temperature = temperature,
            MaxTokens = maxTokens ?? 4096,
            MaxAutoOutputTokens = maxAutoOutputTokens ?? 32768,
            MaxOutputRetries = maxOutputRetries ?? 2,
            ContextLimit = contextLimit,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds ?? 120),
            SystemPrompt = systemPrompt,
        };
    }

    /// <summary>
    /// Resolves the default provider options together with any named profiles in
    /// the config file's <c>models</c> map. Each profile inherits the default
    /// and may override provider, model, endpoint, key, sampling and headers.
    /// </summary>
    public ModelProfileSet ResolveModelProfiles()
    {
        var defaults = ResolveProviderOptions();
        var profiles = new Dictionary<string, LlmProviderOptions>(StringComparer.OrdinalIgnoreCase);
        var consultModel = ConsultModel;

        if (ConfigPath is not null && File.Exists(ConfigPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            var root = doc.RootElement;
            consultModel ??= ReadString(root, "consultModel");
            if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in models.EnumerateObject())
                    profiles[property.Name] = ReadProfile(property.Value, defaults);
            }
        }

        return new ModelProfileSet(defaults, profiles, consultModel);
    }

    private static LlmProviderOptions ReadProfile(JsonElement element, LlmProviderOptions baseOptions)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var id = element.GetString() ?? baseOptions.Model;
            return baseOptions with
            {
                Model = id,
                ContextLimit = id == baseOptions.Model ? baseOptions.ContextLimit : null,
                ExtraBody = id == baseOptions.Model ? baseOptions.ExtraBody : null,
            };
        }
        if (element.ValueKind != JsonValueKind.Object) return baseOptions;

        var kind = ReadKind(element, "provider", baseOptions.Kind);
        // Endpoint, key and gateway headers belong to a provider: a profile that
        // switches provider must supply its own, not inherit the default's.
        var sameProvider = kind == baseOptions.Kind;

        // A context limit belongs to one served model, so a profile pointing
        // elsewhere must declare its own rather than inherit the default's.
        var model = ReadString(element, "model") ?? baseOptions.Model;
        var baseUrl = ReadString(element, "baseUrl") ?? (sameProvider ? baseOptions.BaseUrl : null);
        var sameModel = sameProvider && model == baseOptions.Model && baseUrl == baseOptions.BaseUrl;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sameProvider && baseOptions.Headers is not null)
            foreach (var (name, value) in baseOptions.Headers) headers[name] = value;
        ReadHeaders(element, headers);

        var apiKey = ReadString(element, "apiKey");
        if (element.TryGetProperty("apiKeyEnv", out var envProp) && envProp.ValueKind == JsonValueKind.String)
            apiKey = Environment.GetEnvironmentVariable(envProp.GetString() ?? "") ?? apiKey;

        return baseOptions with
        {
            Kind = kind,
            Model = model,
            BaseUrl = baseUrl,
            ContextLimit = ReadInt(element, "contextLimit") ?? (sameModel ? baseOptions.ContextLimit : null),
            ApiKey = apiKey ?? (sameProvider ? baseOptions.ApiKey : null),
            AzureDeployment = ReadString(element, "azureDeployment") ?? (sameProvider ? baseOptions.AzureDeployment : null),
            AzureApiVersion = ReadString(element, "azureApiVersion") ?? (sameProvider ? baseOptions.AzureApiVersion : null),
            Temperature = ReadDouble(element, "temperature") ?? baseOptions.Temperature,
            MaxTokens = ReadInt(element, "maxTokens") ?? baseOptions.MaxTokens,
            MaxAutoOutputTokens = ReadInt(element, "maxAutoOutputTokens") ?? baseOptions.MaxAutoOutputTokens,
            MaxOutputRetries = ReadInt(element, "maxOutputRetries") ?? baseOptions.MaxOutputRetries,
            Timeout = ReadInt(element, "timeoutSeconds") is { } seconds ? TimeSpan.FromSeconds(seconds) : baseOptions.Timeout,
            SystemPrompt = ReadString(element, "systemPrompt") ?? baseOptions.SystemPrompt,
            Headers = headers.Count > 0 ? headers : null,
            // These fields suit one server and model, so another one must declare its own.
            ExtraBody = ReadExtraBody(element) ?? (sameModel ? baseOptions.ExtraBody : null),
        };
    }

    public long ResolveContextWindowTokens()
    {
        if (ContextWindowTokens is { } commandLineValue) return commandLineValue;
        if (ConfigPath is null || !File.Exists(ConfigPath)) return 128_000;

        using var document = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        return document.RootElement.TryGetProperty("contextWindow", out var value)
               && value.TryGetInt64(out var configured)
            ? configured
            : 128_000;
    }

    private static LlmProviderKind ReadKind(JsonElement root, string name, LlmProviderKind fallback)
        => root.TryGetProperty(name, out var el) ? el.GetString()?.ToLowerInvariant() switch
        {
            "azure" or "azureopenai" => LlmProviderKind.AzureOpenAI,
            "anthropic" or "claude" => LlmProviderKind.Anthropic,
            "gemini" or "google" => LlmProviderKind.Gemini,
            "ollama" => LlmProviderKind.Ollama,
            _ => fallback,
        } : fallback;

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static double? ReadDouble(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    private static int? ReadInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;

    public int ResolveMaxIterations()
    {
        if (MaxIterations is { } commandLine) return Math.Max(1, commandLine);
        if (ConfigPath is not null && File.Exists(ConfigPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (ReadInt(doc.RootElement, "maxIterations") is { } configured)
                return Math.Max(1, configured);
        }
        return 80;
    }

    private static void ReadHeaders(JsonElement root, Dictionary<string, string> headers)
    {
        if (!root.TryGetProperty("headers", out var el) || el.ValueKind != JsonValueKind.Object) return;
        foreach (var property in el.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String)
                headers[property.Name] = property.Value.GetString()!;
    }

    private static Dictionary<string, JsonElement>? ReadExtraBody(JsonElement root)
        => root.TryGetProperty("extraBody", out var el) && el.ValueKind == JsonValueKind.Object
            ? el.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone())
            : null;

    /// <summary>Reads the <c>tools</c> knob from the effective config file (default on).</summary>
    public bool ConfigToolsEnabled()
    {
        if (ConfigPath is null || !File.Exists(ConfigPath)) return true;
        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        if (doc.RootElement.TryGetProperty("tools", out var tools)
            && tools.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return tools.GetBoolean();
        return true;
    }

    /// <summary>Resolves the target log file path from command line flags or config file.</summary>
    public string? ResolveLogPath(string workingDirectory)
    {
        if (LogPath is { } cmd && !string.Equals(cmd, "default", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(cmd, workingDirectory);
        if (string.Equals(LogPath, "default", StringComparison.OrdinalIgnoreCase))
            return DefaultActivityLog(workingDirectory);

        if (ConfigPath is not null && File.Exists(ConfigPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("logFile", out var logFileProp) && logFileProp.ValueKind == JsonValueKind.String)
                return Path.GetFullPath(logFileProp.GetString()!, workingDirectory);
            if (root.TryGetProperty("log", out var logProp))
            {
                if (logProp.ValueKind == JsonValueKind.String)
                    return Path.GetFullPath(logProp.GetString()!, workingDirectory);
                if (logProp.ValueKind is JsonValueKind.True)
                    return DefaultActivityLog(workingDirectory);
            }
        }
        return null;
    }

    private static string DefaultActivityLog(string workingDirectory)
    {
        var noahPath = Path.Combine(workingDirectory, ".noah", "activity.log");
        var irlPath = Path.Combine(workingDirectory, ".irl", "activity.log");
        if (!Directory.Exists(Path.Combine(workingDirectory, ".noah")) && Directory.Exists(Path.Combine(workingDirectory, ".irl")))
            return irlPath;
        return noahPath;
    }
}

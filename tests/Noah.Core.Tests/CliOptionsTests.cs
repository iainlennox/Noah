using Noah.Cli;
using Noah.Sdk.LLM;

namespace Noah.Core.Tests;

public class CliOptionsTests
{
    [Theory]
    [InlineData("gemini")]
    [InlineData("google")]
    public void ResolveProviderOptions_MapsGeminiAliases(string provider)
    {
        var options = CliOptions.Parse(["--provider", provider]);

        Assert.Equal(LlmProviderKind.Gemini, options.ResolveProviderOptions().Kind);
    }

    [Fact]
    public void ResolveProviderOptions_ReadsGeminiFromConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"provider":"gemini","model":"gemini-2.5-flash"}""");
        try
        {
            var resolved = CliOptions.Parse(["--config", path]).ResolveProviderOptions();

            Assert.Equal(LlmProviderKind.Gemini, resolved.Kind);
            Assert.Equal("gemini-2.5-flash", resolved.Model);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExtraBody_BelongsToTheModelThatDeclaresIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            {
              "model": "qwen",
              "baseUrl": "https://host.test/v1",
              "extraBody": { "reasoning_effort": "low", "provider": { "quantizations": ["int4"] } },
              "models": {
                "warm": { "temperature": 0.9 },
                "deep": { "extraBody": { "reasoning_effort": "high" } },
                "other": { "model": "glm" },
                "short": "glm"
              }
            }
            """);
        try
        {
            var options = CliOptions.Parse(["--config", path]);
            var set = options.ResolveModelProfiles();

            var body = options.ResolveProviderOptions().ExtraBody!;
            Assert.Equal("low", body["reasoning_effort"].GetString());
            Assert.Equal("int4", body["provider"].GetProperty("quantizations")[0].GetString());
            Assert.Equal("low", set.Profiles["warm"].ExtraBody!["reasoning_effort"].GetString());
            Assert.Equal("high", set.Profiles["deep"].ExtraBody!["reasoning_effort"].GetString());
            Assert.Null(set.Profiles["other"].ExtraBody);
            Assert.Null(set.Profiles["short"].ExtraBody);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveModelProfiles_ParsesModelsAndConsultModel()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            {
              "provider": "anthropic",
              "model": "claude-sonnet-4",
              "consultModel": "duck",
              "models": {
                "duck": { "provider": "gemini", "model": "gemini-2.5-pro", "apiKeyEnv": "GEMINI_API_KEY" },
                "fast": "claude-haiku"
              }
            }
            """);
        try
        {
            var set = CliOptions.Parse(["--config", path]).ResolveModelProfiles();

            Assert.Equal("duck", set.ConsultModel);
            Assert.Equal(2, set.Profiles.Count);
            Assert.Equal(LlmProviderKind.Gemini, set.Profiles["duck"].Kind);
            Assert.Equal("gemini-2.5-pro", set.Profiles["duck"].Model);
            Assert.Equal(LlmProviderKind.Anthropic, set.Profiles["fast"].Kind);
            Assert.Equal("claude-haiku", set.Profiles["fast"].Model);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveModelProfiles_CrossProviderProfileDoesNotInheritEndpointOrKey()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            {
              "provider": "openai-compatible",
              "model": "deepseek-v4",
              "baseUrl": "https://gateway.example/v1",
              "apiKey": "gateway-key",
              "models": {
                "same": "other-model",
                "duck": { "provider": "gemini", "model": "gemini-3.7-flash" }
              }
            }
            """);
        try
        {
            var set = CliOptions.Parse(["--config", path]).ResolveModelProfiles();

            // A same-provider profile keeps the default endpoint and model family.
            Assert.Equal("https://gateway.example/v1", set.Profiles["same"].BaseUrl);
            Assert.Equal("other-model", set.Profiles["same"].Model);

            // A cross-provider profile must not inherit the gateway's endpoint/key.
            var duck = set.Profiles["duck"];
            Assert.Equal(LlmProviderKind.Gemini, duck.Kind);
            Assert.Null(duck.BaseUrl);
            Assert.Null(duck.ApiKey);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveModelProfiles_CommandLineConsultModelOverridesConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"consultModel":"duck","models":{"duck":{"model":"d"},"fast":{"model":"f"}}}""");
        try
        {
            var set = CliOptions.Parse(["--config", path, "--consult-model", "fast"]).ResolveModelProfiles();

            Assert.Equal("fast", set.ConsultModel);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveProviderOptions_UsesConfiguredMaxTokens()
    {
        var path = WriteConfig(8192);
        try
        {
            var options = CliOptions.Parse(["--config", path]);

            Assert.Equal(8192, options.ResolveProviderOptions().MaxTokens);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveProviderOptions_CommandLineMaxTokensOverridesConfig()
    {
        var path = WriteConfig(8192);
        try
        {
            var options = CliOptions.Parse(["--config", path, "--max-tokens", "16384"]);

            Assert.Equal(16384, options.ResolveProviderOptions().MaxTokens);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveProviderOptions_ReadsAutomaticOutputRetryPolicy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"maxAutoOutputTokens":65536,"maxOutputRetries":3}""");
        try
        {
            var configured = CliOptions.Parse(["--config", path]).ResolveProviderOptions();
            Assert.Equal(65_536, configured.MaxAutoOutputTokens);
            Assert.Equal(3, configured.MaxOutputRetries);

            var commandLine = CliOptions.Parse([
                "--config", path,
                "--max-auto-output-tokens", "16384",
                "--max-output-retries", "1"]).ResolveProviderOptions();
            Assert.Equal(16_384, commandLine.MaxAutoOutputTokens);
            Assert.Equal(1, commandLine.MaxOutputRetries);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveProviderOptions_DefaultsMaxTokensWhenUnset()
    {
        var options = CliOptions.Parse([]);

        Assert.Equal(4096, options.ResolveProviderOptions().MaxTokens);
    }

    [Fact]
    public void ResolveContextWindowTokens_UsesConfigAndCommandLineOverride()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"contextWindow":256000}""");
        try
        {
            Assert.Equal(256_000, CliOptions.Parse(["--config", path]).ResolveContextWindowTokens());
            Assert.Equal(
                512_000,
                CliOptions.Parse(["--config", path, "--context-window", "512000"]).ResolveContextWindowTokens());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveMaxIterations_UsesConfigAndCommandLineOverride()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"maxIterations":60}""");
        try
        {
            Assert.Equal(60, CliOptions.Parse(["--config", path]).ResolveMaxIterations());
            Assert.Equal(
                120,
                CliOptions.Parse(["--config", path, "--max-iterations", "120"]).ResolveMaxIterations());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parse_RalphModeUsesBoundedDefaultsAndOverrides()
    {
        var defaults = CliOptions.Parse(["ralph"]);
        Assert.Equal("ralph", defaults.Mode);
        Assert.Equal(10, defaults.RalphIterations);
        Assert.Equal(2, defaults.RalphMaxNoProgress);

        var configured = CliOptions.Parse([
            "ralph", "--ralph-iterations", "6", "--ralph-max-no-progress", "3"]);
        Assert.Equal(6, configured.RalphIterations);
        Assert.Equal(3, configured.RalphMaxNoProgress);
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["ralph", "--ralph-iterations", "0"]));
    }

    [Fact]
    public void Parse_DebugModeLoadsRepeatSettings()
    {
        var options = CliOptions.Parse([
            "debug", "--prompt-file", "business-central-e2e", "--debug-runs", "3",
            "--debug-business-central"]);

        Assert.Equal("debug", options.Mode);
        Assert.Equal("business-central-e2e", options.PromptFile);
        Assert.Equal(3, options.DebugRuns);
        Assert.True(options.DebugBusinessCentral);
        Assert.Equal("Contoso", options.DebugBusinessCentralProfile);
        Assert.Equal("28.2.0.0", options.DebugBusinessCentralApplication);
        Assert.Throws<ArgumentException>(() => CliOptions.Parse([
            "debug", "--prompt", "one", "--prompt-file", "two.md"]));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse([
            "debug", "--prompt", "one", "--debug-runs", "0"]));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse([
            "tui", "--debug-business-central"]));
    }

    [Fact]
    public void BusinessCentralDebugModeUsesInteractiveUserInterface()
    {
        var options = CliOptions.Parse(["debug", "--debug-business-central"]);

        Assert.IsType<SpectreUserInterface>(Program.CreateUserInterface(options, "debug"));
        Assert.True(Program.CreateUserInterface(options, "debug").IsInteractive);
    }

    [Fact]
    public void ResolvePrompt_LoadsFileIndependentlyOfTargetWorkingDirectory()
    {
        var launchDirectory = Path.Combine(Path.GetTempPath(), $"noah-prompt-{Guid.NewGuid():N}");
        var applicationDirectory = Path.Combine(Path.GetTempPath(), $"noah-app-{Guid.NewGuid():N}");
        Directory.CreateDirectory(launchDirectory);
        Directory.CreateDirectory(Path.Combine(applicationDirectory, "prompts"));
        File.WriteAllText(Path.Combine(applicationDirectory, "prompts", "repeatable.md"), "Run the diagnostic.");
        try
        {
            var options = CliOptions.Parse(["debug", "--prompt-file", "repeatable"]);

            Assert.Equal("Run the diagnostic.", options.ResolvePrompt(launchDirectory, applicationDirectory));
        }
        finally
        {
            Directory.Delete(launchDirectory, true);
            Directory.Delete(applicationDirectory, true);
        }
    }

    private static string WriteConfig(int maxTokens)
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""{"maxTokens":{{maxTokens}}}""");
        return path;
    }

    [Fact]
    public void ResolveLogPath_DefaultsWhenFlagGivenWithoutPath()
    {
        var options = CliOptions.Parse(["--log"]);
        Assert.Equal("default", options.LogPath);
        Assert.Equal(
            Path.Combine("/test/cwd", ".noah", "activity.log"),
            options.ResolveLogPath("/test/cwd"));
    }

    [Fact]
    public void ResolveLogPath_UsesCommandLinePath()
    {
        var options = CliOptions.Parse(["--log", "custom.log"]);
        Assert.Equal("custom.log", options.LogPath);
        Assert.Equal(
            Path.Combine(Path.GetFullPath("/test/cwd"), "custom.log"),
            options.ResolveLogPath("/test/cwd"));

        var optionsFile = CliOptions.Parse(["--log-file", "other.jsonl"]);
        Assert.Equal("other.jsonl", optionsFile.LogPath);
        Assert.Equal(
            Path.Combine(Path.GetFullPath("/test/cwd"), "other.jsonl"),
            optionsFile.ResolveLogPath("/test/cwd"));
    }

    [Fact]
    public void ResolveLogPath_ReadsFromConfigFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"logFile":"config-run.log"}""");
        try
        {
            var options = CliOptions.Parse(["--config", path]);
            Assert.Equal(
                Path.Combine(Path.GetFullPath("/test/cwd"), "config-run.log"),
                options.ResolveLogPath("/test/cwd"));
        }
        finally
        {
            File.Delete(path);
        }

        var pathBool = Path.Combine(Path.GetTempPath(), $"irl-options-{Guid.NewGuid():N}.json");
        File.WriteAllText(pathBool, """{"log":true}""");
        try
        {
            var options = CliOptions.Parse(["--config", pathBool]);
            Assert.Equal(
                Path.Combine("/test/cwd", ".noah", "activity.log"),
                options.ResolveLogPath("/test/cwd"));
        }
        finally
        {
            File.Delete(pathBool);
        }
    }

    [Fact]
    public void ResolveLogPath_FallsBackToLegacyIrlActivityLogIfPresent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"noah-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, ".irl"));
        File.WriteAllText(Path.Combine(tempDir, ".irl", "activity.log"), "log");
        try
        {
            var options = CliOptions.Parse(["--log"]);
            Assert.Equal(
                Path.Combine(tempDir, ".irl", "activity.log"),
                options.ResolveLogPath(tempDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}

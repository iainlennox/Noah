using Noah.Cli;
using Noah.Core.Context;
using Noah.Extensions.BusinessCentral;
using System.Text.Json;

namespace Noah.Core.Tests;

public sealed class BusinessCentralDebugBootstrapTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), $"noah-bc-debug-{Guid.NewGuid():N}");

    public BusinessCentralDebugBootstrapTests()
    {
        var skillDirectory = Path.Combine(_directory, "skills", "business-central-al");
        Directory.CreateDirectory(skillDirectory);
        File.WriteAllText(
            Path.Combine(skillDirectory, "SKILL.md"),
            "---\ndescription: Test Business Central skill.\n---\n\nDebug skill instructions.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public async Task PrepareLoadsPostureGuardsAndVsCodeStateWithoutDisablingReview()
    {
        await using var agent = TestAgentFactory.Create(new FakeLlm(), _directory);
        agent.Skills.Add(new FileSystemSkillProvider(Path.Combine(_directory, "skills")));
        var output = new StringWriter();

        await BusinessCentralDebugBootstrap.PrepareAsync(
            agent,
            new BusinessCentralAuthoringOptions(),
            [new BusinessCentralEnvironmentProfile
            {
                Name = "Contoso UK — Test-Sandbox",
                Publisher = "Contoso Ltd",
                EnvironmentType = "Sandbox",
                EnvironmentName = "Test-Sandbox",
                Company = "Contoso UK",
            }],
            "Contoso",
            "28.2.0.0",
            output,
            CancellationToken.None,
            _ => Task.FromResult(new VsCodeConnectionResult(
                VsCodeConnectionState.Connected,
                "VS Code connected.")));

        Assert.Contains("### Loaded skill: business-central-al", agent.Context.SystemOverride);
        Assert.Contains("Debug skill instructions.", agent.Context.SystemOverride);
        Assert.Equal(BusinessCentralRepositoryScope.FindBoundary(_directory), agent.Guards.ConfinementRoot);
        Assert.Contains("\"kind\":\"debugsetup\"", output.ToString());
        Assert.Contains("\"reviewPolicy\":\"enabled\"", output.ToString());
        Assert.Contains("\"state\":\"connected\"", output.ToString());
        using var setup = JsonDocument.Parse(output.ToString());
        Assert.Equal("Contoso UK — Test-Sandbox", setup.RootElement.GetProperty("profile").GetString());
        Assert.Equal("28.2.0.0", setup.RootElement.GetProperty("application").GetString());
        Assert.Equal(
            "agent-driven-interactive",
            setup.RootElement.GetProperty("setup").GetProperty("mode").GetString());
    }

    [Fact]
    public void SelectProfileAcceptsUniquePartialNameAndRejectsAmbiguity()
    {
        var profiles = new[]
        {
            new BusinessCentralEnvironmentProfile { Name = "Contoso UK — Test-Sandbox" },
            new BusinessCentralEnvironmentProfile { Name = "Fabrikam Sandbox" },
        };

        Assert.Equal(
            "Contoso UK — Test-Sandbox",
            BusinessCentralDebugBootstrap.SelectProfile(profiles, "Contoso").Name);
        Assert.Throws<ArgumentException>(() => BusinessCentralDebugBootstrap.SelectProfile(
            [.. profiles, new BusinessCentralEnvironmentProfile { Name = "Contoso US" }], "Contoso"));
    }

}

using Noah.Cli;
using Noah.Extensions.BusinessCentral;

namespace Noah.Core.Tests;

public sealed class BusinessCentralProfileTests
{
    [Theory]
    [InlineData("26", "26.0.0.0")]
    [InlineData("26.1", "26.1.0.0")]
    [InlineData("26.1.2.3", "26.1.2.3")]
    [InlineData("", null)]
    [InlineData("latest", null)]
    public void NormalizeVersion_ProducesFourPartAlVersion(string input, string? expected)
    {
        Assert.Equal(expected, TuiApp.NormalizeVersion(input));
    }

    [Theory]
    [InlineData("26.0.0.0", "15.0")]
    [InlineData("27.0.0.0", "16.0")]
    [InlineData("28.0.0.0", "17.0")]
    public void RuntimeForApplication_UsesBusinessCentralRuntimeMapping(string application, string expected)
    {
        Assert.Equal(expected, TuiApp.RuntimeForApplication(application));
    }

    [Fact]
    public void Load_ReadsNamedCustomerEnvironments()
    {
        var path = Path.Combine(Path.GetTempPath(), $"irl-bc-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path,
            """
            {
              "businessCentral": {
                "authoring": {
                  "companyName": "Contoso Ltd.",
                  "developerName": "Ada Lovelace",
                  "developerEmail": "ada@contoso.example",
                  "codeunitHeader": "consultant",
                  "requireCopyright": true,
                  "requireXmlDocumentation": false
                },
                "git": {
                  "baseBranch": "develop",
                  "remoteName": "upstream",
                  "pullBeforeWork": false,
                  "allowOffline": true
                },
                "environments": [
                  {
                    "name": "Contoso Sandbox",
                    "publisher": "Contoso",
                    "application": "26.0.0.0",
                    "platform": "26.0.0.0",
                    "runtime": "15.0",
                    "idFrom": 70000000,
                    "idTo": 70000999,
                    "environmentType": "Sandbox",
                    "environmentName": "Contoso-Sandbox",
                    "tenant": "contoso.onmicrosoft.com",
                    "company": "Contoso Ltd."
                  }
                ]
              }
            }
            """);

        try
        {
            var profile = Assert.Single(BusinessCentralProfileLoader.Load(path));
            Assert.Equal("Contoso Sandbox", profile.Name);
            Assert.Equal("Contoso", profile.Publisher);
            Assert.Equal(70000000, profile.IdFrom);
            Assert.Equal("Contoso-Sandbox", profile.EnvironmentName);
            Assert.Equal("Contoso Ltd.", profile.Company);
            var authoring = BusinessCentralProfileLoader.LoadAuthoring(path);
            Assert.Equal("Contoso Ltd.", authoring.CompanyName);
            Assert.Equal("Ada Lovelace", authoring.DeveloperName);
            Assert.Equal("ada@contoso.example", authoring.DeveloperEmail);
            Assert.Equal("consultant", authoring.NormalizedCodeunitHeader);
            Assert.True(authoring.RequireCopyright);
            Assert.False(authoring.RequireXmlDocumentation);
            Assert.True(authoring.IsComplete);
            var git = BusinessCentralProfileLoader.LoadGit(path);
            Assert.Equal("develop", git.BaseBranch);
            Assert.Equal("upstream", git.RemoteName);
            Assert.False(git.PullBeforeWork);
            Assert.True(git.AllowOffline);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AuthoringOptions_DefaultToProjectStyleAndDescribePromptPolicy()
    {
        var authoring = new BusinessCentralAuthoringOptions();

        Assert.Equal("project", authoring.NormalizedCodeunitHeader);
        Assert.False(authoring.RequireCopyright);
        Assert.True(authoring.RequireXmlDocumentation);
        Assert.Contains("Codeunit header profile: project", authoring.PromptSection());
        Assert.Contains("Copyright banner required: false", authoring.PromptSection());
        Assert.Contains("XML documentation required: true", authoring.PromptSection());
    }

    [Fact]
    public void AuthoringOptions_FallBackToProjectForUnknownHeaderStyle()
    {
        var authoring = new BusinessCentralAuthoringOptions { CodeunitHeader = "verbose" };

        Assert.Equal("project", authoring.NormalizedCodeunitHeader);
    }
}

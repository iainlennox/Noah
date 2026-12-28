using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Noah.Core.Hooks;
using Noah.Core.Tools;
using Noah.Core.UI;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Context;
using Noah.Sdk.Extensions;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Core.Tests;

public sealed class BusinessCentralToolsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"irl-al-{Guid.NewGuid():N}");

    public BusinessCentralToolsTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "app.json"),
            """
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "name": "Warehouse Sample",
              "publisher": "IRL",
              "version": "1.0.0.0",
              "platform": "26.0.0.0",
              "application": "26.0.0.0",
              "runtime": "15.0",
              "idRanges": [{ "from": 50100, "to": 50149 }]
            }
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public async Task ProjectTool_ReturnsManifestAndWorkspaceFacts()
    {
        Directory.CreateDirectory(Path.Combine(_directory, ".alpackages"));
        File.WriteAllBytes(Path.Combine(_directory, ".alpackages", "System.app"), []);
        File.WriteAllText(Path.Combine(_directory, "Customer.al"), "table 50100 Sample { }");

        var result = await new AlProjectTool().ExecuteAsync(Context(), NoahJson.Parse("{}"), CancellationToken.None);

        Assert.False(result.IsError);
        using var json = JsonDocument.Parse(result.ToText());
        Assert.Equal("Warehouse Sample", json.RootElement.GetProperty("manifest").GetProperty("name").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("alSourceFiles").GetInt32());
        Assert.Equal("System.app", json.RootElement.GetProperty("symbolPackages")[0].GetString());
    }

    [Fact]
    public async Task ProjectTool_RejectsAdjacentProjectOutsideCurrentGitRepository()
    {
        var repository = Path.Combine(_directory, "current-repository");
        var adjacent = Path.Combine(_directory, "adjacent-extension");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        Directory.CreateDirectory(adjacent);
        File.Copy(Path.Combine(_directory, "app.json"), Path.Combine(repository, "app.json"));
        File.Copy(Path.Combine(_directory, "app.json"), Path.Combine(adjacent, "app.json"));
        var context = new ToolContext
        {
            Services = null!,
            UserInterface = new NullUserInterface(),
            WorkingDirectory = repository,
        };
        var arguments = NoahJson.Parse("{\"project\":" + JsonSerializer.Serialize(adjacent) + "}");

        var result = await new AlProjectTool().ExecuteAsync(context, arguments, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("outside the current Business Central repository boundary", result.ToText());
        Assert.Contains("Neighboring repositories cannot be used", result.ToText());
    }

    [Fact]
    public async Task ObjectsTool_ParsesQuotedNamesAndExtensionTargets()
    {
        File.WriteAllText(Path.Combine(_directory, "Objects.al"),
            """
            namespace Noah.Warehouse;

            table 50100 "IRL Parcel"
            {
            }

            pageextension 50101 "IRL Customer Card" extends "Customer Card"
            {
            }

            interface "IRL Shippable"
            {
            }
            """);

        var result = await new AlObjectsTool().ExecuteAsync(Context(), NoahJson.Parse("{}"), CancellationToken.None);

        Assert.False(result.IsError);
        using var json = JsonDocument.Parse(result.ToText());
        var objects = json.RootElement.GetProperty("objects").EnumerateArray().ToList();
        Assert.Equal(3, objects.Count);
        Assert.Equal("IRL Parcel", objects[0].GetProperty("name").GetString());
        Assert.Equal("Customer Card", objects[1].GetProperty("extends").GetString());
        Assert.False(objects[2].TryGetProperty("id", out _));
    }

    [Fact]
    public void Extension_RegistersOnlyBusinessCentralPrimitives()
    {
        var registry = new ToolRegistry();
        new BusinessCentralExtension().Initialize(new ExtensionContext
        {
            Tools = registry,
            Hooks = new HookCollection(),
            UserInterface = new NullUserInterface(),
            Services = null!,
            WorkingDirectory = _directory,
        });

        Assert.Equal(
            ["al_audit", "al_bug", "al_build", "al_downloadsymbols", "al_init", "al_objects", "al_project", "al_questions", "al_symbolsearch", "al_test", "al_validate", "al_workflow", "microsoft_docs_fetch", "microsoft_docs_search"],
            registry.Schemas.Select(x => x.Name).ToArray());
        Assert.Equal(BusinessCentralExtension.ToolNames, registry.Schemas.Select(x => x.Name));
    }

    [Fact]
    public void Extension_SchemasDeclareUnconditionallyRequiredArguments()
    {
        var registry = new ToolRegistry();
        new BusinessCentralExtension().Initialize(new ExtensionContext
        {
            Tools = registry,
            Hooks = new HookCollection(),
            UserInterface = new NullUserInterface(),
            Services = null!,
            WorkingDirectory = _directory,
        });
        var expected = new Dictionary<string, string[]>
        {
            ["al_bug"] = ["title", "description", "evidence"],
            ["al_questions"] = ["questions"],
            ["al_symbolsearch"] = ["purpose"],
            ["al_validate"] = ["action", "description"],
            ["al_workflow"] = ["action"],
            ["microsoft_docs_fetch"] = ["url"],
            ["microsoft_docs_search"] = ["query"],
        };

        foreach (var (toolName, requiredArguments) in expected)
        {
            var schema = Assert.Single(registry.Schemas, candidate => candidate.Name == toolName);
            var required = schema.Parameters!.RootElement.GetProperty("required")
                .EnumerateArray()
                .Select(item => item.GetString())
                .ToArray();
            Assert.Equal(requiredArguments, required);
        }
    }

    [Fact]
    public async Task BugTool_CreatesSequentialConsultantReadableFindings()
    {
        var tool = new AlBugTool(new BusinessCentralAuthoringOptions
        {
            CompanyName = "Contoso Ltd",
            DeveloperName = "Ada Lovelace",
            DeveloperEmail = "ada@contoso.example",
        });

        var first = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """
            {
              "title":"Posting date is not validated",
              "description":"Orders can be posted with a date outside the permitted accounting period.",
              "severity":"High",
              "affectedAreas":["Sales posting","src/codeunits/OrderPosting.al"],
              "evidence":["The posting path assigns Posting Date without calling Validate.","The permitted-period check is therefore not invoked."],
              "reproductionSteps":["Close the accounting period.","Post an order dated in that period."],
              "expectedBehavior":"Posting is rejected with the standard permitted-period validation.",
              "actualBehavior":"The order posts successfully.",
              "recommendation":"Validate the posting date before the posting routine commits data."
            }
            """), CancellationToken.None);
        var second = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"title":"Archive flag remains false","description":"The archive indicator is not updated.","evidence":["The archive subscriber exits before assigning the flag."]}"""),
            CancellationToken.None);

        Assert.False(first.IsError, first.Error);
        Assert.False(second.IsError, second.Error);
        using var firstResult = JsonDocument.Parse(first.ToText());
        using var secondResult = JsonDocument.Parse(second.ToText());
        Assert.Equal("Bug001", firstResult.RootElement.GetProperty("bugId").GetString());
        Assert.Equal("Bug002", secondResult.RootElement.GetProperty("bugId").GetString());
        var firstPath = firstResult.RootElement.GetProperty("path").GetString()!;
        Assert.Equal("Bug001-posting-date-is-not-validated.md", Path.GetFileName(firstPath));
        var document = File.ReadAllText(firstPath);
        Assert.Contains("Company:      Contoso Ltd", document);
        Assert.Contains("Author:       Ada Lovelace <ada@contoso.example>", document);
        Assert.Contains("# Bug001: Posting date is not validated", document);
        Assert.Contains("| Severity | High |", document);
        Assert.Contains("## What was found", document);
        Assert.Contains("## Evidence", document);
        Assert.Contains("## How to reproduce", document);
        Assert.Contains("## Recommended next step", document);
    }

    [Fact]
    public async Task BugTool_RequiresEvidenceAndConfiguredAuthorIdentity()
    {
        var withoutIdentity = await new AlBugTool().ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"title":"Finding","description":"Description","evidence":["Observed"]}"""),
            CancellationToken.None);
        var withoutEvidence = await new AlBugTool(new BusinessCentralAuthoringOptions
        {
            CompanyName = "Contoso Ltd",
            DeveloperName = "Ada Lovelace",
            DeveloperEmail = "ada@contoso.example",
        }).ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"title":"Finding","description":"Description"}"""),
            CancellationToken.None);

        Assert.True(withoutIdentity.IsError);
        Assert.Contains("authoring identity", withoutIdentity.ToText());
        Assert.True(withoutEvidence.IsError);
        Assert.Contains("evidence", withoutEvidence.ToText());
        Assert.False(Directory.Exists(Path.Combine(_directory, AlBugTool.BugsPath)));
    }

    [Fact]
    public void Extension_RegistersConsultReviewRoles()
    {
        var services = new Noah.Core.Di.Container();
        var roles = new Noah.Sdk.LLM.ConsultRoleRegistry();
        services.RegisterInstance(roles);

        new BusinessCentralExtension().Initialize(new ExtensionContext
        {
            Tools = new ToolRegistry(),
            Hooks = new HookCollection(),
            UserInterface = new NullUserInterface(),
            Services = services,
            WorkingDirectory = _directory,
        });

        Assert.Contains(BusinessCentralConsultPrompts.SpecReviewRole, roles.Names);
        Assert.Contains(BusinessCentralConsultPrompts.CodeReviewRole, roles.Names);
        Assert.Equal(BusinessCentralConsultPrompts.SpecReview, roles.Resolve(BusinessCentralConsultPrompts.SpecReviewRole));
    }

    [Fact]
    public async Task DownloadSymbolsTool_UsesGlobalSourcesAndReportsDownloadedPackages()
    {
        var downloader = new RecordingSymbolDownloader(request =>
        {
            File.WriteAllBytes(Path.Combine(request.Project, ".alpackages", "System.app"), []);
            return new AlSymbolDownloadResponse(false, "Symbols downloaded.");
        });

        var result = await new AlDownloadSymbolsTool(downloader).ExecuteAsync(
            Context(), NoahJson.Parse("""{"globalSourcesOnly":true}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(Assert.Single(downloader.Requests).GlobalSourcesOnly);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.Equal("System.app", output.RootElement.GetProperty("downloaded")[0].GetString());
        Assert.Equal("System.app", output.RootElement.GetProperty("symbolPackages")[0].GetString());
    }

    [Fact]
    public async Task DownloadSymbolsTool_ReturnsMcpFailureToTheAgent()
    {
        var downloader = new RecordingSymbolDownloader(_ =>
            new AlSymbolDownloadResponse(true, "No matching package was found."));

        var result = await new AlDownloadSymbolsTool(downloader).ExecuteAsync(
            Context(), NoahJson.Parse("{}"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("No matching package was found", result.ToText());
    }

    [Fact]
    public async Task SymbolSearchTool_ForwardsFocusedDependencyFiltersAndBoundsResults()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """{"symbols":[{"name":"Validate","kind":"Method","containerName":"Customer"}],"truncated":false}"""));
        var arguments = NoahJson.Parse(
            """
            {"purpose":"inspect Customer validation API","query":"Validate","objectName":"Customer","memberKinds":["Method"],
             "access":["Public"],"scope":"dependencies","limit":500}
            """);

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), arguments, CancellationToken.None);

        Assert.False(result.IsError);
        var request = Assert.Single(searcher.Requests);
        Assert.Equal("Validate", request.Query);
        Assert.Equal("Customer", request.Filters["objectName"]!.GetValue<string>());
        Assert.Equal("Method", request.Filters["memberKinds"]![0]!.GetValue<string>());
        Assert.Equal("Public", request.Filters["access"]![0]!.GetValue<string>());
        Assert.Equal("dependencies", request.Filters["scope"]!.GetValue<string>());
        Assert.Equal("name", request.Filters["match"]!.GetValue<string>());
        Assert.Equal(20, request.Filters["limit"]!.GetValue<int>());
        using var output = JsonDocument.Parse(result.ToText());
        Assert.Equal("Validate", output.RootElement.GetProperty("symbols")[0].GetProperty("name").GetString());
        Assert.Equal(1, output.RootElement.GetProperty("review").GetProperty("resultCount").GetInt32());
    }

    [Fact]
    public async Task SymbolSearchTool_RequiresAQuery()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false, "{}"));

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), NoahJson.Parse("""{"purpose":"find required API"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(searcher.Requests);
        Assert.Contains("query", result.ToText());
    }

    [Fact]
    public async Task SymbolSearchTool_DefaultsQueryToWildcardWhenFiltersAreSpecified()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """{"symbols":[{"name":"Sales Header","kind":"Table","containerName":""}],"truncated":false}"""));
        var arguments = NoahJson.Parse("""{"purpose":"inspect sales fields","objectName":"Sales Header"}""");

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), arguments, CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        var request = Assert.Single(searcher.Requests);
        Assert.Equal("*", request.Query);
        Assert.Equal("dependencies", request.Filters["scope"]!.GetValue<string>());
        Assert.Equal("name", request.Filters["match"]!.GetValue<string>());
        Assert.Equal(20, request.Filters["limit"]!.GetValue<int>());
    }

    [Fact]
    public async Task SymbolSearchTool_RejectsAnUnfilteredWildcard()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false, "{}"));

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), NoahJson.Parse("""{"purpose":"list everything","query":"*"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(searcher.Requests);
        Assert.Contains("requires objectName, kinds or memberKinds", result.ToText());
    }

    [Fact]
    public async Task SymbolSearchTool_RejectsEquivalentQueryVariantsForTheSamePurpose()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """{"symbols":[],"truncated":false}"""));
        var tool = new AlSymbolSearchTool(searcher);

        var first = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"purpose":"find release document API","query":"*Release*Sales*Doc*"}"""), CancellationToken.None);
        var repeated = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"purpose":"find release document API","query":"Release Sales Document"}"""), CancellationToken.None);

        Assert.False(first.IsError, first.Error);
        Assert.True(repeated.IsError);
        Assert.Single(searcher.Requests);
        Assert.Contains("equivalent symbol search", repeated.ToText());
    }

    [Fact]
    public async Task SymbolSearchTool_StopsAfterThreeEmptySearchesForTheSamePurpose()
    {
        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """{"symbols":[],"truncated":false}"""));
        var tool = new AlSymbolSearchTool(searcher);

        foreach (var query in new[] { "Release", "Posting", "Reopen" })
        {
            var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
                $$"""{"purpose":"find lifecycle API","query":"{{query}}"}"""), CancellationToken.None);
            Assert.False(result.IsError, result.Error);
        }
        var stopped = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"purpose":"find lifecycle API","query":"Archive"}"""), CancellationToken.None);

        Assert.True(stopped.IsError);
        Assert.Equal(3, searcher.Requests.Count);
        Assert.Contains("Three symbol searches", stopped.ToText());
    }

    [Fact]
    public async Task SymbolSearchTool_EnrichesFieldMetadataFromProjectSource()
    {
        File.WriteAllText(Path.Combine(_directory, "LocalTable.al"),
            """
            table 50110 "Local Order"
            {
                fields
                {
                    field(1; "Order No."; Code[20]) { }
                    field(2; "Total Amount"; Decimal)
                    {
                        FieldClass = FlowField;
                        CalcFormula = sum("Sales Line"."Amount" where("Document No." = field("Order No.")));
                    }
                }
            }
            """);

        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """
            {
              "symbols": [
                {
                  "name": "Order No.",
                  "kind": "Field",
                  "containerName": "Local Order"
                },
                {
                  "name": "Total Amount",
                  "kind": "Field",
                  "containerName": "Local Order"
                }
              ]
            }
            """));

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), NoahJson.Parse("""{"purpose":"inspect local order fields","objectName":"Local Order"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var doc = JsonDocument.Parse(result.ToText());
        var symbols = doc.RootElement.GetProperty("symbols");
        Assert.Equal(2, symbols.GetArrayLength());

        var orderNo = symbols[0];
        Assert.Equal("Order No.", orderNo.GetProperty("name").GetString());
        Assert.Equal("Normal", orderNo.GetProperty("fieldClass").GetString());

        var totalAmount = symbols[1];
        Assert.Equal("Total Amount", totalAmount.GetProperty("name").GetString());
        Assert.Equal("FlowField", totalAmount.GetProperty("fieldClass").GetString());
        Assert.Contains("sum(", totalAmount.GetProperty("calcFormula").GetString()!);
    }

    [Fact]
    public async Task SymbolSearchTool_EnrichesFieldMetadataFromPackageWithNavxHeader()
    {
        AlPackageSymbolReader.ClearCache();
        var packagesDir = Path.Combine(_directory, ".alpackages");
        Directory.CreateDirectory(packagesDir);
        var appPath = Path.Combine(packagesDir, "TestApp.app");

        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("SymbolReference.json");
                using (var entryStream = entry.Open())
                using (var writer = new StreamWriter(entryStream, System.Text.Encoding.UTF8))
                {
                    writer.Write(
                        """
                        {
                          "Tables": [
                            {
                              "Name": "Sales Header",
                              "Fields": [
                                {
                                  "Name": "No.",
                                  "Properties": []
                                },
                                {
                                  "Name": "Amount Including VAT",
                                  "Properties": [
                                    { "Name": "FieldClass", "Value": "FlowField" },
                                    { "Name": "CalcFormula", "Value": "sum(\"Sales Line\".\"Amount\")" }
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                        """);
                    writer.Flush();
                }
            }

            var zipBytes = ms.ToArray();
            using (var file = File.Create(appPath))
            {
                Span<byte> navx = stackalloc byte[40];
                "NAVX"u8.CopyTo(navx);
                file.Write(navx);
                file.Write(zipBytes);
            }
        }

        Assert.True(AlPackageSymbolReader.TryGetFieldMetadata(_directory, "Sales Header", "No.", out var testFc, out var testCf));
        Assert.Equal("Normal", testFc);

        var searcher = new RecordingSymbolSearcher(_ => new AlSymbolSearchResponse(false,
            """
            {
              "symbols": [
                {
                  "name": "No.",
                  "kind": "Field",
                  "containerName": "Sales Header"
                },
                {
                  "name": "Amount Including VAT",
                  "kind": "Field",
                  "containerName": "Sales Header"
                }
              ]
            }
            """));

        var result = await new AlSymbolSearchTool(searcher).ExecuteAsync(
            Context(), NoahJson.Parse("""{"purpose":"inspect sales header fields","objectName":"Sales Header"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var doc = JsonDocument.Parse(result.ToText());
        var symbols = doc.RootElement.GetProperty("symbols");
        Assert.Equal(2, symbols.GetArrayLength());

        var noField = symbols[0];
        Assert.Equal("Normal", noField.GetProperty("fieldClass").GetString());

        var amountField = symbols[1];
        Assert.Equal("FlowField", amountField.GetProperty("fieldClass").GetString());
        Assert.Equal("sum(\"Sales Line\".\"Amount\")", amountField.GetProperty("calcFormula").GetString());
    }

    [Fact]
    public async Task InitTool_CreatesCompileReadyTemplateWithoutOverwritingExistingProject()
    {
        var target = Path.Combine(_directory, "new-extension");
        var arguments = NoahJson.Parse("""{"project":"new-extension","name":"Parcel Tools","publisher":"Contoso"}""");

        var first = await new AlInitTool().ExecuteAsync(Context(), arguments, CancellationToken.None);
        var second = await new AlInitTool().ExecuteAsync(Context(), arguments, CancellationToken.None);

        Assert.False(first.IsError);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "app.json")));
        Assert.Equal("Parcel Tools", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal("Contoso", manifest.RootElement.GetProperty("publisher").GetString());
        Assert.Equal(string.Empty, manifest.RootElement.GetProperty("EULA").GetString());
        Assert.False(manifest.RootElement.TryGetProperty("eula", out _));
        Assert.False(manifest.RootElement.TryGetProperty("application", out _));
        Assert.False(manifest.RootElement.TryGetProperty("platform", out _));
        Assert.Equal(50100, manifest.RootElement.GetProperty("idRanges")[0].GetProperty("from").GetInt32());
        Assert.Empty(Directory.EnumerateFiles(target, "*.al", SearchOption.AllDirectories));
        Assert.Contains(".irl/evidence/", File.ReadAllText(Path.Combine(target, ".gitignore")));
        Assert.Contains(".irl/session.json", File.ReadAllText(Path.Combine(target, ".gitignore")));
        Assert.Contains(".irl/business-central-workflow.json", File.ReadAllText(Path.Combine(target, ".gitignore")));
        Assert.True(Directory.Exists(Path.Combine(target, "Docs")));
        Assert.True(Directory.Exists(Path.Combine(target, "src", "codeunits")));
        Assert.True(Directory.Exists(Path.Combine(target, "src", "tables")));
        Assert.True(File.Exists(Path.Combine(target, ".vscode", "launch.json")));
        Assert.Contains("# Parcel Tools", File.ReadAllText(Path.Combine(target, "README.md")));
        Assert.Contains("`50100-50149`", File.ReadAllText(Path.Combine(target, "README.md")));
        Assert.Contains("## [Unreleased]", File.ReadAllText(Path.Combine(target, "CHANGELOG.md")));
        Assert.True(Directory.Exists(Path.Combine(target, ".git")));
        using var result = JsonDocument.Parse(first.ToText());
        Assert.True(result.RootElement.GetProperty("git").GetProperty("initialized").GetBoolean());
        Assert.True(result.RootElement.GetProperty("git").GetProperty("baselineCommitCreated").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(result.RootElement.GetProperty("git").GetProperty("commit").GetString()));
        Assert.StartsWith("noah/parcel-tools-", result.RootElement.GetProperty("git").GetProperty("branch").GetString());
        Assert.True(second.IsError);
        Assert.Contains("already contains an AL project", second.ToText());
    }

    [Fact]
    public async Task InitTool_ScaffoldsWorkingDirectoryAfterWorkflowInitialization()
    {
        var target = Path.Combine(_directory, "workflow-extension");
        Directory.CreateDirectory(target);
        var context = new ToolContext
        {
            Services = null!,
            UserInterface = new NullUserInterface(),
            WorkingDirectory = target,
        };
        await WorkflowTool().ExecuteAsync(context, NoahJson.Parse(
            """{"action":"initialize","title":"Workflow Extension","prompt":"Build it","questions":[]}"""),
            CancellationToken.None);

        var result = await new AlInitTool().ExecuteAsync(
            context,
            NoahJson.Parse("""{"name":"Workflow Extension"}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.True(File.Exists(Path.Combine(target, "app.json")));
        Assert.True(File.Exists(Path.Combine(target, "Docs", "extension-spec.md")));
        using var output = JsonDocument.Parse(result.ToText());
        var branch = output.RootElement.GetProperty("git").GetProperty("branch").GetString();
        Assert.StartsWith("noah/workflow-extension-", branch);
        var workflow = await AlWorkflowTool.ReadStateAsync(
            Path.Combine(target, AlWorkflowTool.StatePath), CancellationToken.None);
        Assert.Equal(branch, workflow?.Branch);
        Assert.Equal("main", workflow?.BaseBranch);
        Assert.False(string.IsNullOrWhiteSpace(workflow?.BaseRevision));
    }

    [Fact]
    public async Task InitTool_PreservesExistingWorkspaceFilesWithoutCreatingGitHistory()
    {
        var target = Path.Combine(_directory, "existing-workspace");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "notes.txt"), "keep me");
        var context = new ToolContext
        {
            Services = null!,
            UserInterface = new NullUserInterface(),
            WorkingDirectory = target,
        };

        var result = await new AlInitTool().ExecuteAsync(
            context,
            NoahJson.Parse("""{"name":"Existing Workspace Extension"}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(target, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(target, "app.json")));
        Assert.False(Directory.Exists(Path.Combine(target, ".git")));
        Assert.Contains("Existing workspace content was preserved", result.ToText());
    }

    [Fact]
    public async Task InitTool_DoesNotCreateNestedRepositoryInsideExistingRepository()
    {
        var repository = Path.Combine(_directory, "existing-repository");
        var target = Path.Combine(repository, "new-extension");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        File.WriteAllText(Path.Combine(repository, ".git", "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(target);

        var result = await new AlInitTool().ExecuteAsync(
            new ToolContext
            {
                Services = null!,
                UserInterface = new NullUserInterface(),
                WorkingDirectory = repository,
            },
            NoahJson.Parse("""{"project":"new-extension","name":"Nested Extension"}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.False(Directory.Exists(Path.Combine(target, ".git")));
        using var output = JsonDocument.Parse(result.ToText());
        var git = output.RootElement.GetProperty("git");
        Assert.Equal(repository, git.GetProperty("repository").GetString());
        Assert.False(git.GetProperty("initialized").GetBoolean());
        Assert.False(git.GetProperty("baselineCommitCreated").GetBoolean());
        Assert.Contains("existing Git repository", git.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task InitTool_AppliesCustomerEnvironmentToManifestAndLaunchConfiguration()
    {
        var target = Path.Combine(_directory, "customer-extension");
        var arguments = NoahJson.Parse(
            """
            {
              "project": "customer-extension",
              "publisher": "Contoso",
              "application": "26.0.0.0",
              "runtime": "15.0",
              "idFrom": 70000000,
              "idTo": 70000999,
              "environmentType": "Sandbox",
              "environmentName": "Contoso-Sandbox",
              "tenant": "contoso.onmicrosoft.com",
              "company": "Contoso Ltd."
            }
            """);

        var result = await new AlInitTool().ExecuteAsync(Context(), arguments, CancellationToken.None);

        Assert.False(result.IsError);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "app.json")));
        Assert.Equal("Contoso", manifest.RootElement.GetProperty("publisher").GetString());
        Assert.Equal("26.0.0.0", manifest.RootElement.GetProperty("application").GetString());
        Assert.Equal("26.0.0.0", manifest.RootElement.GetProperty("platform").GetString());
        Assert.Equal(70000000, manifest.RootElement.GetProperty("idRanges")[0].GetProperty("from").GetInt32());
        using var launch = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, ".vscode", "launch.json")));
        var configuration = launch.RootElement.GetProperty("configurations")[0];
        Assert.Equal("Contoso-Sandbox", configuration.GetProperty("environmentName").GetString());
        Assert.Equal("contoso.onmicrosoft.com", configuration.GetProperty("tenant").GetString());
        Assert.Equal("Contoso Ltd.", configuration.GetProperty("startupCompany").GetString());
    }

    [Fact]
    public async Task WorkflowTool_PersistsConfirmedSpecAndSequentialTaskProgress()
    {
        var tool = WorkflowTool();
        var ui = new InteractiveQuestionsUi();

        var initialized = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Sales Order Dates","prompt":"Fix date handling","questions":["Which dates?","What is expected?"]}"""), CancellationToken.None);
        var drafted = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"draft","clarifications":"Order date only.","specification":"Validate the order date before release."}"""), CancellationToken.None);
        var unreviewedConfirmation = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"confirm"}"""), CancellationToken.None);
        await new AlQuestionsTool((_, _) => Task.FromResult(true)).ExecuteAsync(
            Context(ui), ConfirmationQuestion(), CancellationToken.None);
        var confirmed = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"confirm"}"""), CancellationToken.None);
        var planned = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Add validation","Add tests"]}"""), CancellationToken.None);
        var unreviewedStart = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"start","taskNumber":1}"""), CancellationToken.None);
        await new AlQuestionsTool((_, _) => Task.FromResult(true)).ExecuteAsync(
            Context(ui), PlanConfirmationQuestion(), CancellationToken.None);
        var planConfirmed = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"confirm_plan"}"""), CancellationToken.None);
        var outOfOrder = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"start","taskNumber":2}"""), CancellationToken.None);
        var started = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"start","taskNumber":1}"""), CancellationToken.None);
        var completed = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"complete","taskNumber":1}"""), CancellationToken.None);

        Assert.False(initialized.IsError);
        Assert.False(drafted.IsError);
        Assert.True(unreviewedConfirmation.IsError);
        Assert.False(confirmed.IsError);
        Assert.False(planned.IsError);
        Assert.True(unreviewedStart.IsError);
        Assert.False(planConfirmed.IsError);
        Assert.True(outOfOrder.IsError);
        Assert.False(started.IsError);
        Assert.False(completed.IsError);
        var spec = File.ReadAllText(Path.Combine(_directory, "Docs", "extension-spec.md"));
        Assert.Contains("**Status:** Confirmed", spec);
        Assert.Contains("Fix date handling", spec);
        var plan = File.ReadAllText(Path.Combine(_directory, "Docs", "implementation-plan.md"));
        Assert.Contains("- [x] 1. Add validation", plan);
        Assert.Contains("- [ ] 2. Add tests", plan);
        using var result = JsonDocument.Parse(completed.ToText());
        Assert.Equal("complete", result.RootElement.GetProperty("tasks")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task WorkflowTool_SmallEditCreatesBranchWithoutPlanAndRequiresValidation()
    {
        var evidence = new VerificationEvidenceStore();
        var synchronizer = new RecordingRepositorySynchronizer(new AlRepositorySyncResult(
            Required: true,
            Succeeded: true,
            Repository: _directory,
            BaseBranch: "main",
            Upstream: "origin/main"));
        var tool = WorkflowTool(synchronizer: synchronizer, evidence: evidence);

        var initialized = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize_small","title":"Correct tooltip","prompt":"Correct a typo in the tooltip"}"""),
            CancellationToken.None);
        var missingValidation = await tool.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"complete_small"}"""), CancellationToken.None);
        var receipt = new ValidationReceipt(
            "validation-small-edit",
            DateTimeOffset.UtcNow,
            _directory,
            "manual",
            "Reviewed the corrected tooltip",
            null,
            null,
            true,
            "Confirmed interactively by the developer.",
            string.Empty,
            VerificationEvidenceStore.HashProjectInputs(_directory));
        await evidence.RecordValidationAsync(_directory, receipt, CancellationToken.None);
        var completed = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"complete_small","validationReceiptIds":["validation-small-edit"]}"""),
            CancellationToken.None);

        Assert.False(initialized.IsError, initialized.Error);
        using (var output = JsonDocument.Parse(initialized.ToText()))
        {
            Assert.Equal("implementing-small", output.RootElement.GetProperty("phase").GetString());
            Assert.True(output.RootElement.GetProperty("isSmallEdit").GetBoolean());
            Assert.False(output.RootElement.TryGetProperty("specPath", out _));
            Assert.False(output.RootElement.TryGetProperty("planPath", out _));
            Assert.StartsWith("noah/correct-tooltip-", output.RootElement.GetProperty("branch").GetString());
        }
        Assert.Single(synchronizer.BranchNames);
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.SpecPath)));
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.PlanPath)));
        Assert.True(missingValidation.IsError);
        Assert.Contains("validationReceiptIds", missingValidation.ToText());
        Assert.False(completed.IsError, completed.Error);
        using var completedOutput = JsonDocument.Parse(completed.ToText());
        Assert.Equal("complete", completedOutput.RootElement.GetProperty("phase").GetString());
        Assert.Equal(
            "validation-small-edit",
            completedOutput.RootElement.GetProperty("validationReceiptIds")[0].GetString());
    }

    [Fact]
    public async Task ValidationTool_RecordsInteractiveManualReceiptBoundToCurrentSource()
    {
        var evidence = new VerificationEvidenceStore();
        var result = await new AlValidationTool(evidence).ExecuteAsync(
            Context(new InteractiveQuestionsUi()),
            NoahJson.Parse(
                """{"action":"confirm_manual","description":"Confirmed the corrected caption in the customer card."}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        var id = output.RootElement.GetProperty("validationReceiptId").GetString();
        Assert.NotNull(id);
        var receipt = evidence.GetValidationReceipt(_directory, id!);
        Assert.NotNull(receipt);
        Assert.Equal("manual", receipt.Kind);
        Assert.True(receipt.Succeeded);
        Assert.Equal(VerificationEvidenceStore.HashProjectInputs(_directory), receipt.SourceHash);
        Assert.True(File.Exists(Path.Combine(
            _directory, VerificationEvidenceStore.EvidenceDirectory, id + ".json")));
    }

    [Fact]
    public async Task ValidationTool_RejectsManualReceiptWithoutInteractiveConfirmation()
    {
        var result = await new AlValidationTool(new VerificationEvidenceStore()).ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"action":"confirm_manual","description":"Checked posting behavior."}"""),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("interactive user confirmation", result.ToText());
    }

    [Fact]
    public async Task ValidationTool_RunsSupportedTestRunnerWithoutShellAndRecordsReceipt()
    {
        var evidence = new VerificationEvidenceStore();
        var result = await new AlValidationTool(evidence).ExecuteAsync(
            Context(),
            NoahJson.Parse(
                """
                {"action":"run","runner":"dotnet-test","description":"Check the configured .NET test runner.","arguments":["--help"]}
                """),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.True(output.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal(0, output.RootElement.GetProperty("exitCode").GetInt32());
        Assert.StartsWith("dotnet test", output.RootElement.GetProperty("command").GetString());
        var id = output.RootElement.GetProperty("validationReceiptId").GetString()!;
        Assert.Equal("automated", evidence.GetValidationReceipt(_directory, id)?.Kind);
    }

    [Fact]
    public async Task AlTestTool_RunsSelectedTestsAndMarksRunOnlyReceiptAsUnbound()
    {
        WriteSandboxLaunchConfiguration();
        var evidence = new VerificationEvidenceStore();
        var starts = new List<ProcessStartInfo>();
        var bridge = Path.Combine(_directory, "bridge");
        var tool = new AlTestTool(evidence, (start, _, _) =>
        {
            starts.Add(start);
            return Task.FromResult(new AlTestProcessResult(
                0, "{\"passed\":2,\"failed\":0}", string.Empty, false));
        }, bridge);

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            $$"""
            {"alToolPath":{{JsonSerializer.Serialize(Path.Combine(_directory, "altool-test"))}},"codeunitId":50150,"testMethods":["PostsOrder"],"description":"Posting regression"}
            """), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.True(output.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.False(output.RootElement.GetProperty("sourceBindingVerified").GetBoolean());
        Assert.Single(starts);
        Assert.Contains("runtests", starts[0].ArgumentList);
        Assert.Contains("50150", starts[0].ArgumentList);
        Assert.Contains("PostsOrder", starts[0].ArgumentList);
        var receiptId = output.RootElement.GetProperty("validationReceiptId").GetString()!;
        var receipt = evidence.GetValidationReceipt(_directory, receiptId);
        Assert.NotNull(receipt);
        Assert.False(receipt.SourceBindingVerified);
        Assert.Single(Directory.GetFiles(bridge, "test-result-*.json"));
    }

    [Fact]
    public async Task AlTestTool_TreatsStructuredTestFailuresAsFailedWhenProcessExitsCleanly()
    {
        WriteSandboxLaunchConfiguration();
        var evidence = new VerificationEvidenceStore();
        var tool = new AlTestTool(evidence, (_, _, _) =>
            Task.FromResult(new AlTestProcessResult(
                0, "{\"passed\":1,\"failed\":1}", string.Empty, false)),
            Path.Combine(_directory, "bridge"));

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            $$"""
            {"alToolPath":{{JsonSerializer.Serialize(Path.Combine(_directory, "altool-test"))}},"codeunitId":50150}
            """), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.False(output.RootElement.GetProperty("succeeded").GetBoolean());
        var receiptId = output.RootElement.GetProperty("validationReceiptId").GetString()!;
        Assert.False(evidence.GetValidationReceipt(_directory, receiptId)?.Succeeded);
    }

    [Fact]
    public async Task AlTestTool_PublishesCurrentBuildAfterConfirmationAndRecordsBoundReceipt()
    {
        WriteSandboxLaunchConfiguration();
        var evidence = new VerificationEvidenceStore();
        var package = Path.Combine(_directory, "bin", "Warehouse Sample.app");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        await File.WriteAllBytesAsync(package, [1, 2, 3, 4]);
        await evidence.RecordBuildAsync(_directory, new BuildReceipt(
            DateTimeOffset.UtcNow,
            _directory,
            "alc.dll",
            package,
            0,
            true,
            string.Empty,
            string.Empty,
            VerificationEvidenceStore.HashFile(package),
            VerificationEvidenceStore.HashProjectInputs(_directory)), CancellationToken.None);
        var starts = new List<ProcessStartInfo>();
        var tool = new AlTestTool(evidence, (start, _, _) =>
        {
            starts.Add(start);
            return Task.FromResult(start.ArgumentList.Contains("publishapp")
                ? new AlTestProcessResult(0, "published", string.Empty, false)
                : new AlTestProcessResult(0, "{\"passed\":1,\"failed\":0}", string.Empty, false));
        }, Path.Combine(_directory, "bridge"));

        var result = await tool.ExecuteAsync(Context(new InteractiveQuestionsUi()), NoahJson.Parse(
            $$"""
            {"alToolPath":{{JsonSerializer.Serialize(Path.Combine(_directory, "altool-test"))}},"codeunitId":50150,"publishPackages":[{{JsonSerializer.Serialize(package)}}]}
            """), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.True(output.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.True(output.RootElement.GetProperty("sourceBindingVerified").GetBoolean());
        Assert.Equal(2, starts.Count);
        Assert.Contains("publishapp", starts[0].ArgumentList);
        Assert.Contains("Synchronize", starts[0].ArgumentList);
        Assert.Contains("runtests", starts[1].ArgumentList);
        var receiptId = output.RootElement.GetProperty("validationReceiptId").GetString()!;
        Assert.True(evidence.GetValidationReceipt(_directory, receiptId)?.SourceBindingVerified);
    }

    [Fact]
    public async Task AlTestTool_RejectsProductionLaunchConfiguration()
    {
        WriteLaunchConfiguration("Production");
        var invoked = false;
        var tool = new AlTestTool(new VerificationEvidenceStore(), (_, _, _) =>
        {
            invoked = true;
            return Task.FromResult(new AlTestProcessResult(0, string.Empty, string.Empty, false));
        }, Path.Combine(_directory, "bridge"));

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"alToolPath":"altool-test","codeunitId":50150}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("production", result.ToText(), StringComparison.OrdinalIgnoreCase);
        Assert.False(invoked);
    }

    [Fact]
    public async Task WorkflowTool_RejectsStaleSmallEditValidationReceipt()
    {
        var evidence = new VerificationEvidenceStore();
        var tool = WorkflowTool(evidence: evidence);
        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize_small","title":"Small edit","prompt":"Correct a caption"}"""),
            CancellationToken.None);
        var receipt = new ValidationReceipt(
            "validation-before-change", DateTimeOffset.UtcNow, _directory, "manual", "Checked caption",
            null, null, true, "Confirmed", string.Empty,
            VerificationEvidenceStore.HashProjectInputs(_directory));
        await evidence.RecordValidationAsync(_directory, receipt, CancellationToken.None);
        File.WriteAllText(Path.Combine(_directory, "Caption.PageExt.al"), "pageextension 50100 Caption extends \"Customer Card\" { }");

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"complete_small","validationReceiptIds":["validation-before-change"]}"""),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("stale", result.ToText());
    }

    [Fact]
    public async Task WorkflowTool_UsesConfiguredAuthoringMetadata()
    {
        var tool = WorkflowTool(new BusinessCentralAuthoringOptions
        {
            CompanyName = "Contoso Ltd.",
            DeveloperName = "Ada Lovelace",
            DeveloperEmail = "ada@contoso.example",
        });

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Configured metadata","prompt":"Create an extension","questions":[]}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        var specification = File.ReadAllText(Path.Combine(_directory, "Docs", "extension-spec.md"));
        Assert.StartsWith("<!--", specification);
        Assert.Contains("Author:       Ada Lovelace <ada@contoso.example>", specification);
        Assert.Contains("Updated By:   Ada Lovelace <ada@contoso.example>", specification);
    }

    [Fact]
    public async Task WorkflowTool_SynchronizesExistingExtensionBeforeCreatingWorkflow()
    {
        var synchronizer = new RecordingRepositorySynchronizer(new AlRepositorySyncResult(
            Required: true,
            Succeeded: true,
            Repository: _directory,
            BaseBranch: "main",
            Upstream: "origin/main",
            Revision: "0123456789abcdef",
            Message: "Already up to date."));
        var tool = WorkflowTool(synchronizer: synchronizer);

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Synced work","prompt":"Add a feature","questions":[]}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Equal([_directory], synchronizer.WorkingDirectories);
        Assert.Single(synchronizer.BranchNames);
        Assert.StartsWith("noah/synced-work-", synchronizer.BranchNames[0]);
        using var output = JsonDocument.Parse(result.ToText());
        var repositorySync = output.RootElement.GetProperty("repositorySync");
        Assert.Equal("main", repositorySync.GetProperty("baseBranch").GetString());
        Assert.Equal(synchronizer.BranchNames[0], repositorySync.GetProperty("branch").GetString());
        Assert.Equal("origin/main", repositorySync.GetProperty("upstream").GetString());
        Assert.Equal("0123456789abcdef", repositorySync.GetProperty("revision").GetString());
        var state = await AlWorkflowTool.ReadStateAsync(
            Path.Combine(_directory, AlWorkflowTool.StatePath), CancellationToken.None);
        Assert.Equal("main", state?.BaseBranch);
        Assert.Equal("0123456789abcdef", state?.BaseRevision);
    }

    [Fact]
    public async Task WorkflowTool_DoesNotWriteWorkflowWhenRepositorySyncFails()
    {
        var synchronizer = new RecordingRepositorySynchronizer(
            AlRepositorySyncResult.Fail("Check out main or master before starting Business Central changes."));
        var tool = WorkflowTool(synchronizer: synchronizer);

        var result = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Add a feature","questions":[]}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("main or master", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.StatePath)));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Docs")));
    }

    [Fact]
    public async Task WorkflowTool_RejectsTaskProgressFromWrongBranch()
    {
        var synchronizer = new RecordingRepositorySynchronizer(new AlRepositorySyncResult(
            Required: true,
            Succeeded: true,
            Repository: _directory,
            BaseBranch: "main",
            Revision: "base-revision"));
        var tool = WorkflowTool(synchronizer: synchronizer);
        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Branch protected","prompt":"Implement it","questions":[]}"""),
            CancellationToken.None);
        var statePath = Path.Combine(_directory, AlWorkflowTool.StatePath);
        var state = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);
        Assert.NotNull(state);
        await AlWorkflowTool.WriteStateAsync(state! with
        {
            Confirmed = true,
            PlanConfirmed = true,
            Phase = "implementing",
            Tasks = [new AlWorkflowTool.WorkflowTask(1, "Implement", "pending")],
        }, statePath, CancellationToken.None);
        synchronizer.BranchValidation = new(false, "main", "The repository is on the wrong branch.");

        var result = await tool.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"start","taskNumber":1}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("wrong branch", result.ToText());
        Assert.Equal([state.Branch!], synchronizer.ValidatedBranches);
    }

    [Fact]
    public async Task WorkflowTool_RequiresGitForAnExistingExtension()
    {
        var result = await new AlWorkflowTool().ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Add a feature","questions":[]}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("must be inside a Git repository", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.StatePath)));
    }

    [Fact]
    public async Task RepositorySynchronizer_PullsTrackedMainWithFastForwardOnly()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "main", string.Empty),
            new AlGitCommandResult(true, "origin/main", string.Empty),
            new AlGitCommandResult(true, string.Empty, string.Empty),
            new AlGitCommandResult(true, "origin/main", string.Empty),
            new AlGitCommandResult(true, "Already up to date.", string.Empty),
            new AlGitCommandResult(true, "0123456789abcdef", string.Empty),
            new AlGitCommandResult(true, string.Empty, string.Empty));

        var synchronizer = new GitAlRepositorySynchronizer(git);
        var synchronized = await synchronizer
            .SynchronizeAsync(_directory, CancellationToken.None);
        var result = await synchronizer.CreateWorkBranchAsync(
            synchronized, "noah/add-posting-01234567", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("main", result.BaseBranch);
        Assert.Equal("noah/add-posting-01234567", result.Branch);
        Assert.Equal("origin/main", result.Upstream);
        Assert.Equal("0123456789abcdef", result.Revision);
        Assert.Equal(
            [
                "branch --show-current",
                "symbolic-ref --quiet --short refs/remotes/origin/HEAD",
                "status --porcelain --untracked-files=normal",
                "rev-parse --abbrev-ref --symbolic-full-name @{upstream}",
                "pull --ff-only",
                "rev-parse HEAD",
                "switch -c noah/add-posting-01234567",
            ],
            git.Commands);
    }

    [Fact]
    public async Task RepositorySynchronizer_RejectsNonPrimaryBranchBeforePulling()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "feature/new-posting", string.Empty),
            new AlGitCommandResult(true, "origin/main", string.Empty));

        var result = await new GitAlRepositorySynchronizer(git)
            .SynchronizeAsync(_directory, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("base branch 'main'", result.Message);
        Assert.Equal(
            ["branch --show-current", "symbolic-ref --quiet --short refs/remotes/origin/HEAD"],
            git.Commands);
    }

    [Fact]
    public async Task RepositorySynchronizer_RejectsDirtyPrimaryBranchBeforePulling()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "master", string.Empty),
            new AlGitCommandResult(true, "origin/master", string.Empty),
            new AlGitCommandResult(true, " M src/Changed.al", string.Empty));

        var result = await new GitAlRepositorySynchronizer(git)
            .SynchronizeAsync(_directory, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("uncommitted or untracked changes", result.Message);
        Assert.Equal(
            ["branch --show-current", "symbolic-ref --quiet --short refs/remotes/origin/HEAD", "status --porcelain --untracked-files=normal"],
            git.Commands);
    }

    [Fact]
    public async Task RepositorySynchronizer_UsesConfiguredBaseBranchWithoutRemoteDefaultLookup()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "develop", string.Empty),
            new AlGitCommandResult(true, string.Empty, string.Empty),
            new AlGitCommandResult(true, "origin/develop", string.Empty),
            new AlGitCommandResult(true, "Skipped", string.Empty));
        var options = new BusinessCentralGitOptions { BaseBranch = "develop", PullBeforeWork = false };

        var result = await new GitAlRepositorySynchronizer(git, options)
            .SynchronizeAsync(_directory, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("develop", result.BaseBranch);
        Assert.Equal(
            [
                "branch --show-current",
                "status --porcelain --untracked-files=normal",
                "rev-parse --abbrev-ref --symbolic-full-name @{upstream}",
                "rev-parse HEAD",
            ],
            git.Commands);
    }

    [Fact]
    public async Task RepositorySynchronizer_AllowsCleanOfflineBaseBranchWhenConfigured()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "local-main", string.Empty),
            new AlGitCommandResult(false, string.Empty, "remote unavailable"),
            new AlGitCommandResult(true, string.Empty, string.Empty),
            new AlGitCommandResult(false, string.Empty, "no upstream"),
            new AlGitCommandResult(true, "abcdef", string.Empty));
        var options = new BusinessCentralGitOptions { AllowOffline = true };

        var result = await new GitAlRepositorySynchronizer(git, options)
            .SynchronizeAsync(_directory, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("local-main", result.BaseBranch);
        Assert.Null(result.Upstream);
        Assert.Contains("Offline mode", result.Message);
    }

    [Fact]
    public async Task RepositorySynchronizer_AutomaticallyEntersOfflineModeWhenNoRemotesExist()
    {
        CreateGitMarker(_directory);
        var git = new RecordingGitRunner(
            new AlGitCommandResult(true, "main", string.Empty),
            new AlGitCommandResult(false, string.Empty, "fatal: no such ref"),
            new AlGitCommandResult(true, string.Empty, string.Empty),
            new AlGitCommandResult(true, string.Empty, string.Empty),
            new AlGitCommandResult(false, string.Empty, "fatal: no upstream"),
            new AlGitCommandResult(true, "abcdef0123456789", string.Empty));

        var synchronizer = new GitAlRepositorySynchronizer(git);
        var result = await synchronizer.SynchronizeAsync(_directory, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("main", result.BaseBranch);
        Assert.Null(result.Upstream);
        Assert.Contains("Offline mode: local repository has no remotes configured.", result.Message);
        Assert.Equal(
            [
                "branch --show-current",
                "symbolic-ref --quiet --short refs/remotes/origin/HEAD",
                "remote",
                "status --porcelain --untracked-files=normal",
                "rev-parse --abbrev-ref --symbolic-full-name @{upstream}",
                "rev-parse HEAD",
            ],
            git.Commands);
    }

    [Fact]
    public async Task WorkflowTool_ProtectsIncompleteWorkflowFromReplacement()
    {
        var tool = WorkflowTool();
        var initialized = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Original work","prompt":"Build the original feature","questions":[]}"""),
            CancellationToken.None);
        var original = await AlWorkflowTool.ReadStateAsync(
            Path.Combine(_directory, AlWorkflowTool.StatePath), CancellationToken.None);

        var replacement = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Replacement","prompt":"Replace it","questions":[]}"""),
            CancellationToken.None);
        var preserved = await AlWorkflowTool.ReadStateAsync(
            Path.Combine(_directory, AlWorkflowTool.StatePath), CancellationToken.None);

        Assert.False(initialized.IsError);
        Assert.NotNull(original);
        Assert.False(string.IsNullOrWhiteSpace(original.WorkflowId));
        Assert.True(replacement.IsError);
        Assert.Contains("explicitly abandon", replacement.ToText());
        Assert.Equal(original.WorkflowId, preserved?.WorkflowId);
        Assert.Equal("Original work", preserved?.Title);
        Assert.False(Directory.Exists(Path.Combine(_directory, AlWorkflowTool.HistoryPath)));
    }

    [Fact]
    public async Task WorkflowTool_ArchivesCompletedWorkflowBeforeStartingAnother()
    {
        var tool = WorkflowTool();
        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Original Extension","prompt":"Build the original feature","questions":[]}"""),
            CancellationToken.None);
        var statePath = Path.Combine(_directory, AlWorkflowTool.StatePath);
        var originalState = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);
        Assert.NotNull(originalState);
        var original = originalState! with
        {
            Specification = "The approved original specification.",
            Confirmed = true,
            SpecificationReview = "approved",
            PlanConfirmed = true,
            PlanReview = "approved",
            Phase = "complete",
            Tasks = [new AlWorkflowTool.WorkflowTask(1, "Implement original feature", "complete")],
        };
        await AlWorkflowTool.WriteStateAsync(original, statePath, CancellationToken.None);
        File.WriteAllText(Path.Combine(_directory, AlWorkflowTool.SpecPath), "original specification document");
        File.WriteAllText(Path.Combine(_directory, AlWorkflowTool.PlanPath), "original implementation plan");
        File.WriteAllText(Path.Combine(_directory, AlWorkflowTool.VerificationPath), "original verification report");

        var replacement = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Later Change","prompt":"Add the later change","questions":[]}"""),
            CancellationToken.None);

        Assert.False(replacement.IsError);
        using var result = JsonDocument.Parse(replacement.ToText());
        var archive = Assert.IsType<string>(result.RootElement.GetProperty("archivedPath").GetString());
        Assert.True(Directory.Exists(archive));
        Assert.Equal("original specification document", File.ReadAllText(Path.Combine(archive, "extension-spec.md")));
        Assert.Equal("original implementation plan", File.ReadAllText(Path.Combine(archive, "implementation-plan.md")));
        Assert.Equal("original verification report", File.ReadAllText(Path.Combine(archive, "verification-report.md")));
        using var archivedState = JsonDocument.Parse(File.ReadAllText(Path.Combine(archive, "workflow.json")));
        Assert.Equal(original.WorkflowId, archivedState.RootElement.GetProperty("workflowId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(archivedState.RootElement.GetProperty("archivedOn").GetString()));

        var current = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);
        Assert.NotNull(current);
        Assert.NotEqual(original.WorkflowId, current.WorkflowId);
        Assert.Equal("Later Change", current.Title);
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.PlanPath)));
        Assert.False(File.Exists(Path.Combine(_directory, AlWorkflowTool.VerificationPath)));
    }

    [Fact]
    public async Task WorkflowTool_ArchivesExplicitlyAbandonedWorkflow()
    {
        var tool = WorkflowTool();
        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Superseded Work","prompt":"Build the old approach","questions":[]}"""),
            CancellationToken.None);

        var missingReason = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"abandon"}"""), CancellationToken.None);
        var abandoned = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"abandon","abandonmentReason":"The developer selected a different approach."}"""),
            CancellationToken.None);
        var replacement = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","title":"Replacement Work","prompt":"Build the new approach","questions":[]}"""),
            CancellationToken.None);

        Assert.True(missingReason.IsError);
        Assert.False(abandoned.IsError);
        Assert.False(replacement.IsError);
        using var result = JsonDocument.Parse(replacement.ToText());
        var archive = Assert.IsType<string>(result.RootElement.GetProperty("archivedPath").GetString());
        using var archivedState = JsonDocument.Parse(File.ReadAllText(Path.Combine(archive, "workflow.json")));
        Assert.Equal("abandoned", archivedState.RootElement.GetProperty("phase").GetString());
        Assert.Equal(
            "The developer selected a different approach.",
            archivedState.RootElement.GetProperty("abandonmentReason").GetString());
        Assert.Contains("**Status:** Abandoned", File.ReadAllText(Path.Combine(archive, "extension-spec.md")));
    }

    [Fact]
    public async Task WorkflowTool_AssignsStableIdToLegacyState()
    {
        var statePath = Path.Combine(_directory, AlWorkflowTool.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath,
            """
            {
              "title": "Legacy workflow",
              "prompt": "Existing work",
              "phase": "complete",
              "tasks": [{ "number": 1, "title": "Done", "status": "complete" }]
            }
            """);

        var first = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);
        var second = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(32, first.WorkflowId.Length);
        Assert.Equal(first.WorkflowId, second.WorkflowId);
    }

    [Fact]
    public async Task WorkflowTool_DefaultsToLargerContextAndCanIncreaseItDuringPlanning()
    {
        var contextWindow = new TestContextWindowControl(128_000);
        var context = Context(services: contextWindow);
        var workflow = WorkflowTool();
        var initialized = await workflow.ExecuteAsync(
            context,
            NoahJson.Parse("""{"action":"initialize","prompt":"Create an integration","questions":[]}"""),
            CancellationToken.None);

        Assert.False(initialized.IsError);
        Assert.Equal(256_000, contextWindow.ContextWindowTokens);

        await workflow.ExecuteAsync(context, NoahJson.Parse(
            """{"action":"draft","specification":"Integrate the confirmed endpoint."}"""), CancellationToken.None);
        await new AlQuestionsTool((_, _) => Task.FromResult(true)).ExecuteAsync(
            Context(new InteractiveQuestionsUi(), contextWindow), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(context, NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);
        var planned = await workflow.ExecuteAsync(
            Context(services: contextWindow),
            NoahJson.Parse(
                """{"action":"plan","tasks":["Implement integration"],"contextWindowTokens":512000}"""),
            CancellationToken.None);

        Assert.False(planned.IsError);
        Assert.Equal(512_000, contextWindow.ContextWindowTokens);
    }

    [Fact]
    public async Task WorkflowPlan_AppendsReadmeAndChangelogTask()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        await new AlQuestionsTool((_, _) => Task.FromResult(true)).ExecuteAsync(
            Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        var planned = await workflow.ExecuteAsync(
            Context(),
            NoahJson.Parse("""{"action":"plan","tasks":["Implement posting validation"]}"""),
            CancellationToken.None);

        Assert.False(planned.IsError, planned.Error);
        using var output = JsonDocument.Parse(planned.ToText());
        var tasks = output.RootElement.GetProperty("tasks").EnumerateArray().ToArray();
        Assert.Equal(2, tasks.Length);
        Assert.Contains("README and CHANGELOG", tasks[1].GetProperty("title").GetString());
    }

    [Fact]
    public async Task WorkflowCompletion_RequiresReadmeAndChangelogChanges()
    {
        File.WriteAllText(Path.Combine(_directory, "README.md"), "# Existing extension\n");
        File.WriteAllText(Path.Combine(_directory, "CHANGELOG.md"), "# Changelog\n");
        var workflow = WorkflowTool();
        await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Fix posting","questions":[]}"""), CancellationToken.None);
        var statePath = Path.Combine(_directory, AlWorkflowTool.StatePath);
        var initialized = await AlWorkflowTool.ReadStateAsync(statePath, CancellationToken.None);
        Assert.NotNull(initialized);
        await AlWorkflowTool.WriteStateAsync(initialized! with
        {
            Confirmed = true,
            PlanConfirmed = true,
            Phase = "implementing",
            Tasks = [new AlWorkflowTool.WorkflowTask(1, "Update README and CHANGELOG", "in_progress")],
        }, statePath, CancellationToken.None);

        var unchanged = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"complete","taskNumber":1}"""), CancellationToken.None);
        File.AppendAllText(Path.Combine(_directory, "README.md"), "Documents posting validation.\n");
        File.AppendAllText(Path.Combine(_directory, "CHANGELOG.md"), "- Fixed posting validation.\n");
        var updated = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"complete","taskNumber":1}"""), CancellationToken.None);

        Assert.True(unchanged.IsError);
        Assert.Contains("README.md and CHANGELOG.md", unchanged.ToText());
        Assert.False(updated.IsError, updated.Error);
        using var output = JsonDocument.Parse(updated.ToText());
        Assert.Equal("complete", output.RootElement.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task WorkflowTool_RejectsMoreThanFiveQuestionsOrTenTasks()
    {
        var tool = WorkflowTool();
        var tooManyQuestions = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Build it","questions":["1","2","3","4","5","6"]}"""), CancellationToken.None);

        Assert.True(tooManyQuestions.IsError);
        Assert.Contains("five", tooManyQuestions.ToText());

        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Build it","questions":[]}"""), CancellationToken.None);
        await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"draft","specification":"A confirmed scope."}"""), CancellationToken.None);
        await new AlQuestionsTool((_, _) => Task.FromResult(false)).ExecuteAsync(
            Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await tool.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);
        var tooManyTasks = await tool.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["1","2","3","4","5","6","7","8","9","10","11"]}"""), CancellationToken.None);
        Assert.True(tooManyTasks.IsError);
        Assert.Contains("ten", tooManyTasks.ToText());
    }

    [Fact]
    public async Task LegacyWorkflow_RequiresPlanReviewWithoutLosingConfirmedSpecification()
    {
        var stateDirectory = Path.Combine(_directory, ".irl");
        Directory.CreateDirectory(stateDirectory);
        File.WriteAllText(Path.Combine(stateDirectory, "business-central-workflow.json"),
            """
            {"title":"Legacy","prompt":"Build it","specification":"Confirmed scope.","confirmed":true,
             "phase":"implementing","tasks":[{"number":1,"title":"Implement","status":"pending"}]}
            """);

        var status = await WorkflowTool().ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"status"}"""), CancellationToken.None);
        using var json = JsonDocument.Parse(status.ToText());

        Assert.True(json.RootElement.GetProperty("confirmed").GetBoolean());
        Assert.Equal("approved", json.RootElement.GetProperty("specificationReview").GetString());
        Assert.False(json.RootElement.GetProperty("planConfirmed").GetBoolean());
        Assert.Equal("awaiting-plan-confirmation", json.RootElement.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task QuestionsTool_CollectsSelectableAndFreeTextAnswers()
    {
        var result = await new AlQuestionsTool().ExecuteAsync(Context(), NoahJson.Parse(
            """
            {"questions":[
              {"id":"affix","prompt":"Use an affix?","options":["Yes","No"]},
              {"id":"version","prompt":"Target version?","defaultValue":"26.0"}
            ]}
            """), CancellationToken.None);

        Assert.False(result.IsError);
        using var json = JsonDocument.Parse(result.ToText());
        Assert.Equal("Yes", json.RootElement.GetProperty("answers")[0].GetProperty("answer").GetString());
        Assert.Equal("26.0", json.RootElement.GetProperty("answers")[1].GetProperty("answer").GetString());
    }

    [Fact]
    public async Task QuestionsTool_RejectsMoreThanFiveQuestions()
    {
        var result = await new AlQuestionsTool().ExecuteAsync(Context(), NoahJson.Parse(
            """{"questions":[{"id":"1","prompt":"1"},{"id":"2","prompt":"2"},{"id":"3","prompt":"3"},{"id":"4","prompt":"4"},{"id":"5","prompt":"5"},{"id":"6","prompt":"6"}]}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("five", result.ToText());
    }

    [Fact]
    public async Task QuestionsTool_OpensDraftSpecificationBeforeConfirmation()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        string? openedPath = null;
        var ui = new InteractiveQuestionsUi();
        var tool = new AlQuestionsTool((path, _) =>
        {
            openedPath = path;
            return Task.FromResult(true);
        });

        var result = await tool.ExecuteAsync(Context(ui), ConfirmationQuestion(), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Equal(Path.Combine(_directory, "Docs", "extension-spec.md"), openedPath);
        Assert.Contains(ui.Notifications, x => x.Contains("Opened Docs/extension-spec.md", StringComparison.Ordinal));
        Assert.Equal("Confirm specification - create implementation plan", ui.Selected);
    }

    [Fact]
    public async Task QuestionsTool_RequestsManualReviewWhenVsCodeIsNotRunning()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var ui = new InteractiveQuestionsUi();
        var tool = new AlQuestionsTool((_, _) => Task.FromResult(false));

        var result = await tool.ExecuteAsync(Context(ui), ConfirmationQuestion(), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.Contains(ui.Notifications, x => x.Contains("VS Code is not running", StringComparison.Ordinal));
        Assert.Contains(ui.Notifications, x => x.Contains("Review Docs/extension-spec.md manually", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QuestionsTool_DoesNotOpenSpecificationDuringClarificationPhase()
    {
        await WorkflowTool().ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Build it","questions":["Confirm?"]}"""), CancellationToken.None);
        var opened = false;
        var tool = new AlQuestionsTool((_, _) =>
        {
            opened = true;
            return Task.FromResult(true);
        });

        var result = await tool.ExecuteAsync(Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        Assert.False(opened);
    }

    [Fact]
    public async Task WorkflowApproval_RequiresTheSpecificDocumentReviewQuestion()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var arbitraryQuestion = NoahJson.Parse(
            """{"questions":[{"id":"confirm","prompt":"Ready to continue?","options":["Confirm specification","Request changes"]}]}""");
        await new AlQuestionsTool((_, _) => Task.FromResult(true)).ExecuteAsync(
            Context(new InteractiveQuestionsUi()), arbitraryQuestion, CancellationToken.None);

        var confirmed = await WorkflowTool().ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        Assert.True(confirmed.IsError);
        Assert.Contains("review and approve", confirmed.ToText());
    }

    [Fact]
    public async Task SpecificationChanges_RequireFeedbackAndAnotherReview()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        var questions = new AlQuestionsTool((_, _) => Task.FromResult(true));

        await questions.ExecuteAsync(
            Context(new InteractiveQuestionsUi(selectedIndex: 1)), ConfirmationQuestion(), CancellationToken.None);
        var confirmAfterChangesRequested = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);
        var reviseWithoutFeedback = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"draft","specification":"Revised specification."}"""), CancellationToken.None);
        await questions.ExecuteAsync(
            Context(new InteractiveQuestionsUi(inputValue: "Add an explicit posting-date rule.")),
            SpecificationFeedbackQuestion(),
            CancellationToken.None);
        var revised = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"draft","specification":"Revised specification with a posting-date rule."}"""), CancellationToken.None);
        var confirmBeforeSecondReview = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        Assert.True(confirmAfterChangesRequested.IsError);
        Assert.True(reviseWithoutFeedback.IsError);
        Assert.False(revised.IsError, revised.Error);
        Assert.True(confirmBeforeSecondReview.IsError);
    }

    [Fact]
    public async Task PlanChanges_RequireFeedbackAndAnotherReview()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        var questions = new AlQuestionsTool((_, _) => Task.FromResult(true));
        await questions.ExecuteAsync(Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Implement","Test"]}"""), CancellationToken.None);

        string? openedPath = null;
        questions = new AlQuestionsTool((path, _) =>
        {
            openedPath = path;
            return Task.FromResult(true);
        });
        await questions.ExecuteAsync(
            Context(new InteractiveQuestionsUi(selectedIndex: 1)), PlanConfirmationQuestion(), CancellationToken.None);
        var confirmAfterChangesRequested = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"confirm_plan"}"""), CancellationToken.None);
        var reviseWithoutFeedback = await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Inspect","Implement","Test"]}"""), CancellationToken.None);
        await questions.ExecuteAsync(
            Context(new InteractiveQuestionsUi(inputValue: "Add project inspection before implementation.")),
            PlanFeedbackQuestion(),
            CancellationToken.None);
        var revised = await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Inspect","Implement","Test"]}"""), CancellationToken.None);
        var startBeforeSecondReview = await workflow.ExecuteAsync(
            Context(), NoahJson.Parse("""{"action":"start","taskNumber":1}"""), CancellationToken.None);

        Assert.Equal(Path.Combine(_directory, "Docs", "implementation-plan.md"), openedPath);
        Assert.True(confirmAfterChangesRequested.IsError);
        Assert.True(reviseWithoutFeedback.IsError);
        Assert.False(revised.IsError, revised.Error);
        Assert.True(startBeforeSecondReview.IsError);
    }

    [Fact]
    public async Task WorkflowPlan_RejectsPermissionSetBeforeReferencedObjects()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        var questions = new AlQuestionsTool((_, _) => Task.FromResult(true));
        await questions.ExecuteAsync(Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        var result = await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Create permission set for page and codeunit","Create codeunit 50103","Create pages 50101 and 50102","Build"]}"""),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("permission set", result.ToText(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("before", result.ToText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkflowPlan_AcceptsPermissionSetAfterReferencedObjects()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        var questions = new AlQuestionsTool((_, _) => Task.FromResult(true));
        await questions.ExecuteAsync(Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        var result = await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"plan","tasks":["Create codeunit 50103","Create pages 50101 and 50102","Create permission set for page and codeunit","Build"]}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
    }

    [Fact]
    public async Task WorkflowPlan_AcceptsDocumentationTasksWithReportAndChangelogAfterPermissionSet()
    {
        await CreateAwaitingConfirmationWorkflowAsync();
        var workflow = WorkflowTool();
        var questions = new AlQuestionsTool((_, _) => Task.FromResult(true));
        await questions.ExecuteAsync(Context(new InteractiveQuestionsUi()), ConfirmationQuestion(), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse("""{"action":"confirm"}"""), CancellationToken.None);

        var result = await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """
            {
              "action": "plan",
              "tasks": [
                "Create codeunit 50103",
                "Create permission set for page and codeunit",
                "Document test execution results in Docs/verification-report.md and add release notes to CHANGELOG.md"
              ]
            }
            """),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
    }

    [Fact]
    public async Task BuildTool_ReturnsToolErrorWhenCompilerIsUnavailable()
    {
        var arguments = NoahJson.Parse("""{"compilerPath":"compiler-that-does-not-exist"}""");

        var result = await new AlBuildTool().ExecuteAsync(Context(), arguments, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("AL_COMPILER_PATH", result.ToText());
    }

    [Fact]
    public void CompilerLocator_UsesNewestInstalledAlExtension()
    {
        var extensions = Path.Combine(_directory, "extensions");
        var older = Path.Combine(extensions, "ms-dynamics-smb.al-9.0.1", "bin", "alc.dll");
        var newer = Path.Combine(extensions, "ms-dynamics-smb.al-18.0.2", "bin", "alc.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(older)!);
        Directory.CreateDirectory(Path.GetDirectoryName(newer)!);
        File.WriteAllBytes(older, []);
        File.WriteAllBytes(newer, []);

        var compiler = AlCompilerLocator.FindInstalledCompiler([extensions]);

        Assert.Equal(newer, compiler);
    }

    [Fact]
    public async Task MicrosoftLearnSearch_DiscoversRemoteToolAndRecordsEvidence()
    {
        var handler = new SequenceHttpHandler(
            JsonResponse("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"learn","version":"1"}}}""", "session-1"),
            new HttpResponseMessage(HttpStatusCode.Accepted),
            JsonResponse("""{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"microsoft_docs_search","inputSchema":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}]}}"""),
            JsonResponse("""{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"# Record.Validate Method\nhttps://learn.microsoft.com/example"}]}}"""));
        var client = new MicrosoftLearnMcpClient(new HttpClient(handler), new Uri("https://learn.microsoft.com/api/mcp"));
        var result = await new MicrosoftLearnSearchTool(client, new VerificationEvidenceStore()).ExecuteAsync(
            Context(), NoahJson.Parse("""{"query":"Business Central AL Record.Validate method"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var json = JsonDocument.Parse(result.ToText());
        var evidenceId = json.RootElement.GetProperty("evidenceId").GetString()!;
        Assert.StartsWith("mslearn-", evidenceId);
        Assert.True(File.Exists(Path.Combine(_directory, ".noah", "evidence", evidenceId + ".json")));
        Assert.Equal(4, handler.RequestBodies.Count);
        Assert.Contains("\"method\":\"tools/list\"", handler.RequestBodies[2]);
        Assert.Contains("\"name\":\"microsoft_docs_search\"", handler.RequestBodies[3]);
        Assert.Equal("session-1", handler.SessionIds[1]);
    }

    [Fact]
    public async Task MicrosoftLearnSearch_RecordsEvidenceInLegacyIrlDirectoryIfAlreadyPresent()
    {
        var legacyDir = Path.Combine(_directory, ".irl", "evidence");
        Directory.CreateDirectory(legacyDir);

        var handler = new SequenceHttpHandler(
            JsonResponse("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"learn","version":"1"}}}""", "session-1"),
            new HttpResponseMessage(HttpStatusCode.Accepted),
            JsonResponse("""{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"microsoft_docs_search","inputSchema":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}]}}"""),
            JsonResponse("""{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"# Record.Validate Method\nhttps://learn.microsoft.com/example"}]}}"""));
        var client = new MicrosoftLearnMcpClient(new HttpClient(handler), new Uri("https://learn.microsoft.com/api/mcp"));
        var result = await new MicrosoftLearnSearchTool(client, new VerificationEvidenceStore()).ExecuteAsync(
            Context(), NoahJson.Parse("""{"query":"Business Central AL Record.Validate method"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var json = JsonDocument.Parse(result.ToText());
        var evidenceId = json.RootElement.GetProperty("evidenceId").GetString()!;
        Assert.StartsWith("mslearn-", evidenceId);
        Assert.True(File.Exists(Path.Combine(legacyDir, evidenceId + ".json")));
    }

    [Fact]
    public async Task MicrosoftLearnFetch_RejectsNonMicrosoftUrlBeforeNetworkCall()
    {
        var handler = new SequenceHttpHandler();
        var client = new MicrosoftLearnMcpClient(new HttpClient(handler), new Uri("https://learn.microsoft.com/api/mcp"));

        var result = await new MicrosoftLearnFetchTool(client, new VerificationEvidenceStore()).ExecuteAsync(
            Context(), NoahJson.Parse("""{"url":"https://example.com/fake-doc"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(handler.RequestBodies);
    }

    [Fact]
    public async Task AuditTool_UsesRecordedFetchAndBuildEvidence()
    {
        var source = Path.Combine(_directory, "ValidateCustomer.Codeunit.al");
        File.WriteAllText(source, "codeunit 50100 ValidateCustomer { }");
        var evidenceStore = new VerificationEvidenceStore();
        var evidence = await evidenceStore.RecordAsync(
            _directory,
            "fetch",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/methods-auto/record/record-validate-method",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/methods-auto/record/record-validate-method",
            "# Record.Validate Method\nValidates a field.",
            CancellationToken.None);
        await evidenceStore.RecordBuildAsync(_directory, new BuildReceipt(
            DateTimeOffset.Parse("2026-09-13T12:00:00Z"),
            _directory,
            "alc.dll",
            Path.Combine(_directory, "bin", "Warehouse Sample.app"),
            0,
            true,
            "Compilation succeeded",
            string.Empty,
            "sha256:artifact",
            VerificationEvidenceStore.HashProjectInputs(_directory)), CancellationToken.None);

        var arguments = NoahJson.Parse(NoahJson.Serialize(new
        {
            summary = "Validate the customer number",
            claims = new[]
            {
                new
                {
                    claim = "Record.Validate runs field validation logic.",
                    evidence = new[] { new { evidenceId = evidence.Id, quotation = "Validates a field." } },
                    files = new[] { "ValidateCustomer.Codeunit.al" },
                },
            },
        }));
        var result = await new AlAuditTool(evidenceStore, TestAuthoring()).ExecuteAsync(Context(), arguments, CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        var report = File.ReadAllText(Path.Combine(_directory, "Docs", "verification-report.md"));
        Assert.StartsWith("<!--", report);
        Assert.Contains("Author:       Ada Lovelace <ada@contoso.example>", report);
        Assert.Contains("Record.Validate runs field validation logic.", report);
        Assert.Contains("https://learn.microsoft.com/", report);
        Assert.Contains("> Validates a field.", report);
        Assert.Contains("Compiler verified: **yes**", report);
        Assert.Contains(VerificationEvidenceStore.HashFile(source), report);
    }

    [Fact]
    public async Task AuditTool_RejectsModelInventedEvidenceId()
    {
        var result = await new AlAuditTool().ExecuteAsync(Context(), NoahJson.Parse(
            """{"claims":[{"claim":"This API exists.","evidence":[{"evidenceId":"mslearn-invented","quotation":"It exists."}]}]}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("was not created", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, "Docs", "verification-report.md")));
    }

    [Fact]
    public async Task AuditTool_RequiresAuthoringIdentityBeforeWritingReport()
    {
        var evidenceStore = new VerificationEvidenceStore();
        var evidence = await evidenceStore.RecordAsync(
            _directory,
            "fetch",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "# Codeunit object\nDefines a codeunit.",
            CancellationToken.None);

        var result = await new AlAuditTool(evidenceStore).ExecuteAsync(Context(), NoahJson.Parse(NoahJson.Serialize(new
        {
            claims = new[]
            {
                new
                {
                    claim = "The object is a codeunit.",
                    evidence = new[] { new { evidenceId = evidence.Id, quotation = "Defines a codeunit." } },
                },
            },
        })), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("authoring identity", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, "Docs", "verification-report.md")));
    }

    [Fact]
    public async Task AuditTool_AllowsDocumentationToBeExplicitlyNotApplicable()
    {
        var evidence = new VerificationEvidenceStore();
        await evidence.RecordValidationAsync(_directory, new ValidationReceipt(
            "validation-caption",
            DateTimeOffset.UtcNow,
            _directory,
            "manual",
            "Confirmed the corrected caption",
            null,
            null,
            true,
            "Confirmed interactively by the developer.",
            string.Empty,
            VerificationEvidenceStore.HashProjectInputs(_directory)), CancellationToken.None);
        var result = await new AlAuditTool(evidence, TestAuthoring()).ExecuteAsync(
            Context(),
            NoahJson.Parse(
                """
                {
                  "summary":"Correct a local caption typo",
                  "documentationNotApplicableReason":"The edit changes only project-owned caption text and makes no platform-dependent claim."
                }
                """),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.False(output.RootElement.GetProperty("documentationApplicable").GetBoolean());
        Assert.Equal(0, output.RootElement.GetProperty("documentationClaims").GetInt32());
        Assert.True(output.RootElement.GetProperty("behavioralValidationVerified").GetBoolean());
        var report = File.ReadAllText(Path.Combine(_directory, "Docs", "verification-report.md"));
        Assert.Contains("Documentation evidence is **not applicable**", report);
        Assert.Contains("changes only project-owned caption text", report);
        Assert.Contains("Documentation grounded: **not applicable**", report);
        Assert.Contains("Behaviour verified: **yes**", report);
    }

    [Fact]
    public async Task AuditTool_DoesNotCountUnboundAlTestReceiptAsCurrentSourceVerification()
    {
        var evidence = new VerificationEvidenceStore();
        await evidence.RecordValidationAsync(_directory, new ValidationReceipt(
            "validation-run-only",
            DateTimeOffset.UtcNow,
            _directory,
            "business-central-al-tests",
            "Run posting tests against an existing deployment",
            "altool runtests 50150",
            0,
            true,
            "1 passed",
            string.Empty,
            VerificationEvidenceStore.HashProjectInputs(_directory))
        {
            SourceBindingVerified = false,
        }, CancellationToken.None);

        var result = await new AlAuditTool(evidence, TestAuthoring()).ExecuteAsync(
            Context(),
            NoahJson.Parse(
                """
                {
                  "summary":"Run existing posting tests",
                  "documentationNotApplicableReason":"This run makes no platform-dependent documentation claim."
                }
                """),
            CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var output = JsonDocument.Parse(result.ToText());
        Assert.False(output.RootElement.GetProperty("behavioralValidationVerified").GetBoolean());
        var report = File.ReadAllText(Path.Combine(_directory, "Docs", "verification-report.md"));
        Assert.Contains("deployment was not bound to current source", report);
        Assert.Contains("Current-source binding: **not verified**", report);
        Assert.Contains("Behaviour verified: **no**", report);
    }

    [Fact]
    public async Task AuditTool_RequiresClaimsOrNotApplicableReason()
    {
        var result = await new AlAuditTool(new VerificationEvidenceStore(), TestAuthoring()).ExecuteAsync(
            Context(), NoahJson.Parse("{}"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("documentationNotApplicableReason", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, "Docs", "verification-report.md")));
    }

    [Fact]
    public async Task AuditTool_RejectsQuotationNotPresentInFetchedDocument()
    {
        var evidenceStore = new VerificationEvidenceStore();
        var evidence = await evidenceStore.RecordAsync(
            _directory,
            "fetch",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "# Codeunit object\nA codeunit contains AL code.",
            CancellationToken.None);
        var arguments = NoahJson.Parse(NoahJson.Serialize(new
        {
            claims = new[]
            {
                new
                {
                    claim = "A codeunit automatically runs in the background.",
                    evidence = new[] { new { evidenceId = evidence.Id, quotation = "A codeunit always runs in the background." } },
                },
            },
        }));

        var result = await new AlAuditTool(evidenceStore).ExecuteAsync(Context(), arguments, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("was not found verbatim", result.ToText());
        Assert.False(File.Exists(Path.Combine(_directory, "Docs", "verification-report.md")));
    }

    [Fact]
    public async Task AuditTool_DoesNotAcceptStaleCompilerReceipt()
    {
        var evidenceStore = new VerificationEvidenceStore();
        var source = Path.Combine(_directory, "ChangedAfterBuild.al");
        File.WriteAllText(source, "codeunit 50100 BeforeBuild { }");
        var evidence = await evidenceStore.RecordAsync(
            _directory,
            "fetch",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/developer/devenv-codeunit-object",
            "# Codeunit object\nDefines a codeunit.",
            CancellationToken.None);
        var builtHash = VerificationEvidenceStore.HashProjectInputs(_directory);
        await evidenceStore.RecordBuildAsync(_directory, new BuildReceipt(
            DateTimeOffset.UtcNow, _directory, "alc.dll", Path.Combine(_directory, "bin", "sample.app"),
            0, true, string.Empty, string.Empty, "sha256:artifact", builtHash), CancellationToken.None);
        File.WriteAllText(source, "codeunit 50100 AfterBuild { }");

        var result = await new AlAuditTool(evidenceStore, TestAuthoring()).ExecuteAsync(Context(), NoahJson.Parse(NoahJson.Serialize(new
        {
            claims = new[]
            {
                new
                {
                    claim = "The object is a codeunit.",
                    evidence = new[] { new { evidenceId = evidence.Id, quotation = "Defines a codeunit." } },
                    files = new[] { "ChangedAfterBuild.al" },
                },
            },
        })), CancellationToken.None);

        Assert.False(result.IsError, result.Error);
        using var json = JsonDocument.Parse(result.ToText());
        Assert.False(json.RootElement.GetProperty("compilerVerified").GetBoolean());
        Assert.True(json.RootElement.GetProperty("compilerEvidenceStale").GetBoolean());
        Assert.Contains("stale — project inputs changed after compilation", File.ReadAllText(Path.Combine(_directory, "Docs", "verification-report.md")));
    }

    private async Task CreateAwaitingConfirmationWorkflowAsync()
    {
        var workflow = WorkflowTool();
        await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"initialize","prompt":"Build it","questions":[]}"""), CancellationToken.None);
        await workflow.ExecuteAsync(Context(), NoahJson.Parse(
            """{"action":"draft","specification":"A complete draft specification."}"""), CancellationToken.None);
    }

    private static AlWorkflowTool WorkflowTool(
        BusinessCentralAuthoringOptions? authoring = null,
        IAlRepositorySynchronizer? synchronizer = null,
        VerificationEvidenceStore? evidence = null)
        => new(
            authoring ?? new BusinessCentralAuthoringOptions(),
            synchronizer ?? new RecordingRepositorySynchronizer(AlRepositorySyncResult.NotRequired),
            evidence);

    private static BusinessCentralAuthoringOptions TestAuthoring() => new()
    {
        CompanyName = "Contoso Ltd",
        DeveloperName = "Ada Lovelace",
        DeveloperEmail = "ada@contoso.example",
    };

    private sealed class RecordingRepositorySynchronizer(AlRepositorySyncResult result) : IAlRepositorySynchronizer
    {
        public List<string> WorkingDirectories { get; } = [];
        public List<string> BranchNames { get; } = [];
        public List<string> ValidatedBranches { get; } = [];
        public AlWorkBranchValidation BranchValidation { get; set; } = new(true);

        public Task<AlRepositorySyncResult> SynchronizeAsync(string workingDirectory, CancellationToken ct)
        {
            WorkingDirectories.Add(workingDirectory);
            return Task.FromResult(result);
        }

        public Task<AlRepositorySyncResult> CreateWorkBranchAsync(
            AlRepositorySyncResult synchronizedRepository,
            string branchName,
            CancellationToken ct)
        {
            if (!synchronizedRepository.Required) return Task.FromResult(synchronizedRepository);
            BranchNames.Add(branchName);
            return Task.FromResult(synchronizedRepository with
            {
                Branch = branchName,
                Message = $"Repository is up to date and work branch '{branchName}' was created.",
            });
        }

        public Task<AlWorkBranchValidation> ValidateWorkBranchAsync(
            string workingDirectory,
            string expectedBranch,
            CancellationToken ct)
        {
            ValidatedBranches.Add(expectedBranch);
            return Task.FromResult(BranchValidation);
        }
    }

    private sealed class RecordingGitRunner(params AlGitCommandResult[] results) : IAlGitRunner
    {
        private readonly Queue<AlGitCommandResult> _results = new(results);

        public List<string> Commands { get; } = [];

        public Task<AlGitCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken ct)
        {
            Commands.Add(string.Join(' ', arguments));
            return Task.FromResult(_results.Dequeue());
        }
    }

    private static JsonElement ConfirmationQuestion() => NoahJson.Parse(
        """
        {"questions":[{"id":"confirm","prompt":"Does Docs/extension-spec.md accurately describe the extension to build?","options":[
          "Confirm specification - create implementation plan","Request changes"]}]}
        """);

    private static JsonElement PlanConfirmationQuestion() => NoahJson.Parse(
        """
        {"questions":[{"id":"confirm-plan","prompt":"Is Docs/implementation-plan.md the right sequence for implementing the confirmed specification?","options":[
          "Confirm implementation plan - start implementation","Request changes"]}]}
        """);

    private static JsonElement SpecificationFeedbackQuestion() => NoahJson.Parse(
        """{"questions":[{"id":"specification-feedback","prompt":"What should be changed in the specification?"}]}""");

    private static JsonElement PlanFeedbackQuestion() => NoahJson.Parse(
        """{"questions":[{"id":"plan-feedback","prompt":"What should be changed in the implementation plan?"}]}""");

    private ToolContext Context(IUserInterface? ui = null, IServiceProvider? services = null) => new()
    {
        Services = services!,
        UserInterface = ui ?? new NullUserInterface(),
        WorkingDirectory = _directory,
    };

    private void WriteSandboxLaunchConfiguration() => WriteLaunchConfiguration("Sandbox");

    private void WriteLaunchConfiguration(string environmentType)
    {
        var directory = Path.Combine(_directory, ".vscode");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "launch.json"), $$"""
        {
          "version": "0.2.0",
          "configurations": [
            {
              "type": "al",
              "request": "launch",
              "name": "Automated tests",
              "environmentType": "{{environmentType}}",
              "environmentName": "test-sandbox",
              "tenant": "00000000-0000-0000-0000-000000000000",
              "startupCompany": "CRONUS"
            }
          ]
        }
        """);
    }

    private static void CreateGitMarker(string directory)
    {
        var marker = Path.Combine(directory, ".git");
        Directory.CreateDirectory(marker);
        File.WriteAllText(Path.Combine(marker, "HEAD"), "ref: refs/heads/main\n");
    }

    private sealed class TestContextWindowControl(long initialTokens) : IContextWindowControl, IServiceProvider
    {
        public long ContextWindowTokens { get; private set; } = initialTokens;

        public long IncreaseTo(long requestedTokens)
            => ContextWindowTokens = Math.Max(ContextWindowTokens, requestedTokens);

        public object? GetService(Type serviceType)
            => serviceType == typeof(IContextWindowControl) ? this : null;
    }

    private sealed class RecordingSymbolDownloader(
        Func<AlSymbolDownloadRequest, AlSymbolDownloadResponse> response) : IAlSymbolDownloader
    {
        public List<AlSymbolDownloadRequest> Requests { get; } = [];

        public Task<AlSymbolDownloadResponse> DownloadAsync(AlSymbolDownloadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(response(request));
        }
    }

    private sealed class RecordingSymbolSearcher(
        Func<AlSymbolSearchRequest, AlSymbolSearchResponse> response) : IAlSymbolSearcher
    {
        public List<AlSymbolSearchRequest> Requests { get; } = [];

        public Task<AlSymbolSearchResponse> SearchAsync(AlSymbolSearchRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(response(request));
        }
    }

    private sealed class InteractiveQuestionsUi : IUserInterface
    {
        private readonly int _selectedIndex;

        public InteractiveQuestionsUi(int selectedIndex = 0, string inputValue = "")
        {
            _selectedIndex = selectedIndex;
            InputValue = inputValue;
        }

        public bool IsInteractive => true;
        public List<string> Notifications { get; } = [];
        public string? Selected { get; private set; }
        public string InputValue { get; }

        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);

        public Task<string> InputAsync(string prompt, string? defaultValue = null, CancellationToken ct = default)
            => Task.FromResult(string.IsNullOrEmpty(InputValue) ? defaultValue ?? string.Empty : InputValue);

        public Task<T> SelectAsync<T>(string prompt, IReadOnlyList<T> options, CancellationToken ct = default) where T : notnull
        {
            var selected = options[Math.Clamp(_selectedIndex, 0, options.Count - 1)];
            Selected = selected.ToString();
            return Task.FromResult(selected);
        }

        public Task NotifyAsync(string message, CancellationToken ct = default)
        {
            Notifications.Add(message);
            return Task.CompletedTask;
        }

        public Task<string?> EditAsync(string initialContent = "", CancellationToken ct = default)
            => Task.FromResult<string?>(initialContent);
    }

    private static HttpResponseMessage JsonResponse(string body, string? sessionId = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (sessionId is not null) response.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        return response;
    }

    private sealed class SequenceHttpHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<string> RequestBodies { get; } = [];
        public List<string?> SessionIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            SessionIds.Add(request.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.Single() : null);
            if (_responses.Count == 0) throw new InvalidOperationException("No fake MCP response remains.");
            return _responses.Dequeue();
        }
    }
}

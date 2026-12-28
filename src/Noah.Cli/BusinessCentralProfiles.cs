using Noah.Sdk.Json;
using Noah.Extensions.BusinessCentral;

namespace Noah.Cli;

internal sealed record BusinessCentralEnvironmentProfile
{
    public string Name { get; init; } = string.Empty;
    public string? Publisher { get; init; }
    public string? Application { get; init; }
    public string? Platform { get; init; }
    public string? Runtime { get; init; }
    public int? IdFrom { get; init; }
    public int? IdTo { get; init; }
    public string? EnvironmentType { get; init; }
    public string? EnvironmentName { get; init; }
    public string? Tenant { get; init; }
    public string? Company { get; init; }
    public string? Server { get; init; }
    public string? ServerInstance { get; init; }
    public string? Authentication { get; init; }
}

internal static class BusinessCentralProfileLoader
{
    public static IReadOnlyList<BusinessCentralEnvironmentProfile> Load(string? configPath)
    {
        if (configPath is null || !File.Exists(configPath))
            return Array.Empty<BusinessCentralEnvironmentProfile>();

        var config = NoahJson.Deserialize<Root>(File.ReadAllText(configPath));
        var environments = config?.BusinessCentral?.Environments;
        return environments is null
            ? Array.Empty<BusinessCentralEnvironmentProfile>()
            : environments.Where(x => !string.IsNullOrWhiteSpace(x.Name)).ToList();
    }

    public static BusinessCentralAuthoringOptions LoadAuthoring(string? configPath)
    {
        if (configPath is null || !File.Exists(configPath))
            return new BusinessCentralAuthoringOptions();

        var config = NoahJson.Deserialize<Root>(File.ReadAllText(configPath));
        return config?.BusinessCentral?.Authoring ?? new BusinessCentralAuthoringOptions();
    }

    public static BusinessCentralGitOptions LoadGit(string? configPath)
    {
        if (configPath is null || !File.Exists(configPath))
            return new BusinessCentralGitOptions();

        var config = NoahJson.Deserialize<Root>(File.ReadAllText(configPath));
        return config?.BusinessCentral?.Git ?? new BusinessCentralGitOptions();
    }

    public static BusinessCentralTaskOptions LoadTasks(string? configPath)
    {
        if (configPath is null || !File.Exists(configPath))
            return new BusinessCentralTaskOptions();

        var config = NoahJson.Deserialize<Root>(File.ReadAllText(configPath));
        return config?.BusinessCentral?.Tasks ?? new BusinessCentralTaskOptions();
    }

    private sealed record Root
    {
        public BusinessCentralConfiguration? BusinessCentral { get; init; }
    }

    private sealed record BusinessCentralConfiguration
    {
        public BusinessCentralAuthoringOptions? Authoring { get; init; }
        public BusinessCentralGitOptions? Git { get; init; }
        public BusinessCentralTaskOptions? Tasks { get; init; }
        public IReadOnlyList<BusinessCentralEnvironmentProfile>? Environments { get; init; }
    }
}

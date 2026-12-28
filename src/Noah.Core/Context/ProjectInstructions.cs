namespace Noah.Core.Context;

public sealed record ProjectInstructions(string? AgentsPath, string? SystemPath)
{
    public string? AgentsContent => AgentsPath is null ? null : Read(AgentsPath);

    public string? SystemContent => SystemPath is null ? null : Read(SystemPath);

    private static string? Read(string path)
        => File.Exists(path) ? File.ReadAllText(path) : null;
}

/// <summary>
/// Discovers <c>AGENTS.md</c> project instructions and <c>SYSTEM.md</c> overrides
/// by walking up from the working directory.
/// </summary>
public static class ProjectInstructionLoader
{
    public static ProjectInstructions Load(string startDirectory)
        => new(FindUp(startDirectory, "AGENTS.md"), FindUp(startDirectory, "SYSTEM.md"));

    private static string? FindUp(string startDirectory, string fileName)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
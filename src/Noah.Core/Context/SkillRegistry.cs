using Noah.Sdk.Context;

namespace Noah.Core.Context;

/// <summary>Aggregates multiple skill providers into a single lookup view.</summary>
public sealed class SkillRegistry : ISkillProvider
{
    private readonly List<ISkillProvider> _providers = new();

    public void Add(ISkillProvider provider) => _providers.Add(provider);

    public IReadOnlyList<SkillDescriptor> ListSkills()
        => _providers.SelectMany(p => p.ListSkills()).ToList();

    public async Task<string?> GetInstructionsAsync(string name, CancellationToken ct)
    {
        foreach (var provider in _providers)
        {
            var instructions = await provider.GetInstructionsAsync(name, ct).ConfigureAwait(false);
            if (instructions is not null) return instructions;
        }
        return null;
    }
}

/// <summary>
/// Loads skills from <c>{cwd}/.irl/skills/&lt;skill&gt;/SKILL.md</c>. The catalog
/// (name + description) is always visible; full instructions are disclosed on demand.
/// </summary>
public sealed class FileSystemSkillProvider : ISkillProvider
{
    private readonly string _root;

    public FileSystemSkillProvider(string root)
    {
        _root = root;
    }

    public static string DefaultRoot(string cwd)
    {
        var noahSkills = Path.Combine(cwd, ".noah", "skills");
        if (Directory.Exists(noahSkills)) return noahSkills;
        var irlSkills = Path.Combine(cwd, ".irl", "skills");
        if (Directory.Exists(irlSkills)) return irlSkills;
        return noahSkills;
    }

    public IReadOnlyList<SkillDescriptor> ListSkills()
    {
        var result = new List<SkillDescriptor>();
        if (!Directory.Exists(_root)) return result;
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            var md = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(md)) continue;
            var name = new DirectoryInfo(dir).Name;
            var lines = File.ReadLines(md).Take(40).ToList();
            var description = FrontmatterDescription(lines)
                ?? lines.FirstOrDefault(l => l.StartsWith('#'))?.Trim(' ', '#', '\t');
            result.Add(new SkillDescriptor(name, description ?? name, md));
        }
        return result.OrderBy(s => s.Name).ToList();
    }

    private static string? FrontmatterDescription(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0 || !lines[0].Equals("---", StringComparison.Ordinal)) return null;

        foreach (var line in lines.Skip(1))
        {
            if (line.Equals("---", StringComparison.Ordinal)) break;
            if (!line.StartsWith("description:", StringComparison.OrdinalIgnoreCase)) continue;
            return line["description:".Length..].Trim().Trim('"', '\'');
        }

        return null;
    }

    public Task<string?> GetInstructionsAsync(string name, CancellationToken ct)
    {
        var path = Path.Combine(_root, name, "SKILL.md");
        if (!File.Exists(path)) return Task.FromResult<string?>(null);
        return Task.FromResult<string?>(File.ReadAllText(path));
    }
}

internal sealed class EmptySkillProvider : ISkillProvider
{
    public IReadOnlyList<SkillDescriptor> ListSkills() => Array.Empty<SkillDescriptor>();

    public Task<string?> GetInstructionsAsync(string name, CancellationToken ct)
        => Task.FromResult<string?>(null);
}

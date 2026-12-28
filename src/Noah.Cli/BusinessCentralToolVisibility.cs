using System.Text.Json;
using Noah.Core.Engine;
using Noah.Extensions.BusinessCentral;

namespace Noah.Cli;

/// <summary>
/// Describes the Business Central tools to the model only where they can be useful. They
/// take about 4,000 tokens of every request, a large share of a local model's context.
/// Loading a Business Central skill, or opening an AL project, brings them back.
/// </summary>
internal static class BusinessCentralToolVisibility
{
    private const int SearchDepth = 3;

    public static void Attach(Agent agent)
    {
        Update(agent, active: false);
        agent.Hooks.OnToolCall((args, _) =>
        {
            if (args.ToolName == "skill_load"
                && args.Arguments.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && name.GetString()!.StartsWith("business-central", StringComparison.OrdinalIgnoreCase))
                Update(agent, active: true);
            return Task.FromResult(args);
        });
    }

    public static void Update(Agent agent, bool active)
        => agent.Tools.SetHidden(BusinessCentralExtension.ToolNames, !active && !IsBusinessCentralFolder(agent.WorkingDirectory));

    /// <summary>Whether a folder holds an AL project, directly or a few levels down.</summary>
    internal static bool IsBusinessCentralFolder(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = SearchDepth,
            IgnoreInaccessible = true,
        };
        try
        {
            return File.Exists(Path.Combine(directory, "app.json"))
                || File.Exists(Path.Combine(directory, AlWorkflowTool.StatePath))
                || Directory.EnumerateFiles(directory, "*.al", options).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}

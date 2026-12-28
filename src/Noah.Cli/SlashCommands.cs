namespace Noah.Cli;

/// <summary>
/// A built-in slash command. Declared once here and consumed by the dispatcher,
/// the /help table and the composer autocomplete, so commands are remembered in
/// a single place instead of being duplicated across the TUI.
/// </summary>
internal sealed record SlashCommand(string Name, string Description, string Arguments = "");

/// <summary>The canonical list of built-in slash commands.</summary>
internal static class SlashCommands
{
    public static IReadOnlyList<SlashCommand> All { get; } = new SlashCommand[]
    {
        new("help", "show this help"),
        new("status", "show version, model, directory and session id"),
        new("new", "archive the current conversation and start a new session"),
        new("tasks", "work through a Markdown task list, one fresh context per task", "[file | next | done | auto | commit | stop]"),
        new("model", "list or switch the model (profile name or model id)", "[name]"),
        new("tree", "view the session tree"),
        new("branch", "navigate to a node (forks a new path from it)", "[id]"),
        new("current", "print the current node"),
        new("history", "print recent messages"),
        new("details", "expand a hidden tool result (latest when omitted)", "[number]"),
        new("tools", "list registered tools"),
        new("skills", "list available skills"),
        new("BusinessCentral", "guided AL specification, implementation and verification workflow"),
        new("export", "export session as JSON or HTML", "[path]"),
        new("save", "persist the session tree"),
        new("config", "show provider configuration"),
        new("cancel", "cancel the running request"),
        new("yolo", "toggle safety guards on/off (off = unrestricted)"),
        new("sync", "notify the agent of workspace changes (F5)", "[file]"),
        new("exit", "leave the harness"),
        new("quit", "leave the harness"),
    };

    /// <summary>Commands whose name starts with <paramref name="prefix"/> (all when empty).</summary>
    public static IReadOnlyList<SlashCommand> Match(string prefix)
    {
        if (prefix.Length == 0) return All;

        var matches = new List<SlashCommand>();
        foreach (var command in All)
            if (command.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                matches.Add(command);
        return matches;
    }

    public static bool IsExact(string name)
    {
        foreach (var command in All)
            if (string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>The closest command name to <paramref name="name"/>, or null when nothing is close.</summary>
    public static string? Closest(string name)
    {
        if (name.Length == 0) return null;

        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var command in All)
        {
            var distance = Distance(command.Name, name);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = command.Name;
            }
        }

        var threshold = Math.Max(2, name.Length / 2 + 1);
        return bestDistance <= threshold ? best : null;
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}

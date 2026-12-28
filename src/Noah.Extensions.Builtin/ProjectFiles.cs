namespace Noah.Extensions.Builtin;

/// <summary>Walks a folder as a developer would: without build output, dependencies or tool state.</summary>
internal static class ProjectFiles
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".noah", ".irl", ".vs", "node_modules",
    };

    /// <summary>
    /// Files below a folder, down to <paramref name="depth"/> levels of subfolders. A skipped
    /// folder is still searched when it is the starting point or listed in <paramref name="include"/>.
    /// </summary>
    public static IEnumerable<string> Enumerate(string root, int depth = int.MaxValue, IReadOnlyCollection<string>? include = null)
    {
        string[] files, folders;
        try
        {
            files = Directory.GetFiles(root);
            folders = depth > 0 ? Directory.GetDirectories(root) : [];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            yield break;
        }

        Array.Sort(files, StringComparer.Ordinal);
        Array.Sort(folders, StringComparer.Ordinal);
        foreach (var file in files) yield return file;

        var dotnetProject = files.Any(file => file.EndsWith("proj", StringComparison.OrdinalIgnoreCase));
        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            // "bin" holds scripts in some projects, so it is build output only beside a project file.
            var skip = Skipped.Contains(name)
                || (dotnetProject && (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                || new DirectoryInfo(folder).LinkTarget is not null;
            if (skip && include?.Contains(name, StringComparer.OrdinalIgnoreCase) != true) continue;
            foreach (var file in Enumerate(folder, depth == int.MaxValue ? depth : depth - 1, include)) yield return file;
        }
    }

    /// <summary>The path relative to the working directory when it is inside it, otherwise in full.</summary>
    public static string Display(string path, string workingDirectory)
    {
        var relative = Path.GetRelativePath(workingDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? path
            : relative.Replace('\\', '/');
    }
}

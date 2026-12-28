using System.Text.RegularExpressions;

namespace Noah.Extensions.Builtin;

/// <summary>
/// Shortens command output for the model. Every command loses only colour codes and the ends
/// of enormous lines; dotnet output also loses lines that repeat or never help.
/// </summary>
public static partial class CommandOutput
{
    private const int MaxLineLength = 2_000;

    public static string Shorten(string output, string command, string workingDirectory)
    {
        if (output.Length == 0) return output;
        output = AnsiRegex().Replace(output, string.Empty).ReplaceLineEndings("\n");
        var lines = output.Split('\n').AsEnumerable();
        if (DotnetRegex().IsMatch(command)) lines = ShortenDotnet(output, workingDirectory);
        return string.Join('\n', lines.Select(line => line.Length <= MaxLineLength
            ? line
            : $"{line[..MaxLineLength]} [... {line.Length - MaxLineLength} more characters on this line]")).TrimEnd();
    }

    private static List<string> ShortenDotnet(string output, string workingDirectory)
    {
        var folder = workingDirectory.TrimEnd('/', '\\');
        output = output.Replace(folder + Path.DirectorySeparatorChar, string.Empty, StringComparison.Ordinal);
        var kept = new List<string>();
        var diagnostics = new HashSet<string>(StringComparer.Ordinal);
        var previousWasFrame = false;
        foreach (var original in output.Split('\n'))
        {
            var line = ProjectSuffixRegex().Replace(original, string.Empty);
            if (RoutineRegex().IsMatch(line)) continue;

            // The runner announces each failure, then reports it in full.
            if (AnnouncedFailureRegex().Match(line) is { Success: true } failure
                && output.Contains($"Failed {failure.Groups[1].Value} ", StringComparison.Ordinal)) continue;

            // Errors are printed again in the summary, and package warnings once for each project.
            if (DiagnosticRegex().Match(line) is { Success: true } diagnostic
                && !diagnostics.Add(diagnostic.Groups[2].Value.StartsWith("NU", StringComparison.Ordinal)
                    ? line[diagnostic.Groups[1].Index..]
                    : line.Trim())) continue;

            // Of the library calls in a stack trace, the first says what failed.
            var frame = FrameRegex().IsMatch(line);
            if (frame && previousWasFrame && !line.Contains(":line ", StringComparison.Ordinal)) continue;
            previousWasFrame = frame;

            if (line.Length == 0 && (kept.Count == 0 || kept[^1].Length == 0)) continue;
            kept.Add(line);
        }
        return kept;
    }

    [GeneratedRegex(@"\x1b\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"\bdotnet\s+(?:build|test|publish|restore|run|watch|add|ef)\b")]
    private static partial Regex DotnetRegex();

    [GeneratedRegex(@"\s\[[^\[\]]+\.(?:\w+proj|slnx?)(?:::[^\]]*)?\]\s*$")]
    private static partial Regex ProjectSuffixRegex();

    [GeneratedRegex(@"^\s*(?:Determining projects to restore|All projects are up-to-date for restore|Restored .+ \(in |\S+ -> \S.*\.(?:dll|exe)$|Test run for |VSTest version |Starting test execution|A total of \d+ test files matched|--- End of stack trace from previous location|\[xUnit\.net [\d:.]+\]\s+(?:Discover|Start|Finish)|info : (?!PackageReference))")]
    private static partial Regex RoutineRegex();

    [GeneratedRegex(@"^\[xUnit\.net [\d:.]+\]\s+(\S.*?) \[FAIL\]\s*$")]
    private static partial Regex AnnouncedFailureRegex();

    [GeneratedRegex(@"(?:: |^)((?:warning|error|warn :) ([A-Za-z]+\d+):)")]
    private static partial Regex DiagnosticRegex();

    [GeneratedRegex(@"^\s+at \S")]
    private static partial Regex FrameRegex();
}

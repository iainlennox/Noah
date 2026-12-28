using System.Text.RegularExpressions;

namespace Noah.Extensions.Builtin;

/// <summary>Prepares a command line for /bin/sh.</summary>
internal static partial class ShellCommand
{
    // Does nothing in a shell without the option, where setting it directly would end the script.
    private const string PipeFail = "(set -o pipefail) 2>/dev/null && set -o pipefail; ";

    /// <summary>
    /// Makes "dotnet test | tail -20" report the exit code of the tests rather than of tail,
    /// which always succeeds. Applied only where the last command reads everything it is
    /// given: one that stops early, such as head, ends the command before it with an error.
    /// </summary>
    public static string ForSh(string command)
    {
        var plain = QuotedRegex().Replace(command, "\"\"");
        if (UnclearRegex().IsMatch(plain)) return command;
        var statements = StatementRegex().Split(plain.TrimEnd(' ', '\t', '\r', '\n', ';'));
        return statements[..^1].Any(statement => statement.Contains('|')) || !FilteredRegex().IsMatch(statements[^1])
            ? command
            : PipeFail + command;
    }

    [GeneratedRegex("""'[^']*'|"(?:\\.|[^"\\])*"|\\.""", RegexOptions.Singleline)]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"\$\(|`|<<|\bpipefail\b|\|\s*(?:head|less|more|awk|xargs|sh|bash|while)\b|\bgrep\b[^|]*\s-\w*[qm]")]
    private static partial Regex UnclearRegex();

    [GeneratedRegex(@"&&|\|\||;|\n")]
    private static partial Regex StatementRegex();

    [GeneratedRegex(@"\|\s*(?:tail|cat|tee|sort|uniq|grep|egrep|sed|cut|tr|wc)\b[^|]*$")]
    private static partial Regex FilteredRegex();
}

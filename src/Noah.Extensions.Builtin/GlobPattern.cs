using System.Text;
using System.Text.RegularExpressions;

namespace Noah.Extensions.Builtin;

/// <summary>
/// A glob over paths relative to a base directory. Supports <c>*</c>, <c>?</c>,
/// <c>**</c> and <c>{a,b}</c>, and only walks the folders that can match.
/// </summary>
internal sealed class GlobPattern
{
    private readonly Regex _regex;

    /// <summary>The leading folders without wildcards, or empty.</summary>
    public string Folder { get; }

    /// <summary>Folder levels to search below <see cref="Folder"/>.</summary>
    private readonly int _depth;

    private readonly string[] _segments;

    public GlobPattern(string pattern)
    {
        while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        var segments = pattern.Split('/');
        _segments = segments;
        var literal = segments.TakeWhile(s => s.IndexOfAny(['*', '?', '{']) < 0).Count();
        // The last segment names files, even without a wildcard.
        literal = Math.Min(literal, segments.Length - 1);
        Folder = string.Join('/', segments.Take(literal));
        _depth = pattern.Contains("**", StringComparison.Ordinal) || pattern.Contains('{')
            ? int.MaxValue
            : segments.Length - literal - 1;
        _regex = new Regex(ToRegex(pattern), RegexOptions.CultureInvariant
            | (OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase));
    }

    /// <summary>Full paths of matching files. <see cref="Folder"/> must exist under the base.</summary>
    public IEnumerable<string> Enumerate(string baseDirectory)
    {
        return ProjectFiles.Enumerate(Path.Combine(baseDirectory, Folder), _depth, _segments)
            .Where(file => IsMatch(Path.GetRelativePath(baseDirectory, file)));
    }

    public bool IsMatch(string relativePath)
        => _regex.IsMatch(Path.DirectorySeparatorChar == '/' ? relativePath : relativePath.Replace('\\', '/'));

    private static string ToRegex(string pattern)
    {
        // Unbalanced braces are ordinary characters.
        var braces = pattern.Count(c => c == '{') is var open and > 0 && open == pattern.Count(c => c == '}')
            && pattern.IndexOf('{') < pattern.IndexOf('}');
        var regex = new StringBuilder("^");
        var inBraces = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                while (i + 1 < pattern.Length && pattern[i + 1] == '*') i++;
                if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                {
                    i++;
                    regex.Append("(?:[^/]+/)*");
                }
                else
                {
                    regex.Append(".*");
                }
            }
            else if (c == '*') regex.Append("[^/]*");
            else if (c == '?') regex.Append("[^/]");
            else if (braces && c == '{' && !inBraces) { inBraces = true; regex.Append("(?:"); }
            else if (inBraces && c == ',') regex.Append('|');
            else if (inBraces && c == '}') { inBraces = false; regex.Append(')'); }
            else regex.Append(Regex.Escape(c.ToString()));
        }
        if (inBraces) regex.Append(')');
        return regex.Append(@"\z").ToString();
    }
}

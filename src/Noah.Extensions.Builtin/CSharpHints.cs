using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Noah.Extensions.Builtin;

/// <summary>
/// Adds the exact name or namespace of a .NET type to a compiler error that could not find it.
/// A small model tends to look for a misspelled type in one namespace after another, when
/// only its spelling is wrong.
/// </summary>
internal static partial class CSharpHints
{
    private const int MaxHints = 3;
    private const string AttributeSuffix = "Attribute";

    // Keyed by the name written in code, so attributes are without their suffix.
    private static readonly Lazy<Dictionary<string, (SortedSet<string> Namespaces, bool Attribute)>> Types = new(ReadTypes);

    /// <summary>Hints for the errors in some command output, one per line, or an empty string.</summary>
    public static string For(string output)
    {
        if (!output.Contains("error CS", StringComparison.Ordinal)) return string.Empty;
        var hints = new List<string>();
        foreach (Match error in ErrorRegex().Matches(output))
        {
            var hint = error.Groups["nullable"].Success
                ? $"'{error.Groups["nullable"].Value}?' can be null. Check it has a value, then use .Value.{error.Groups["member"].Value}"
                : TypeHint(error.Groups["name"].Value, error.Groups["space"].Value, error.Value.Contains("CS0103"));
            if (hint is not null && !hints.Contains(hint)) hints.Add(hint);
            if (hints.Count == MaxHints) break;
        }
        return string.Join('\n', hints.Select(hint => $"[Noah: {hint}.]"));
    }

    private static string? TypeHint(string name, string searched, bool inExpression)
    {
        // The compiler also reports an attribute with its suffix added.
        while (name.EndsWith(AttributeSuffix, StringComparison.Ordinal) && name.Length > AttributeSuffix.Length)
            name = name[..^AttributeSuffix.Length];
        // An attribute cannot be what an expression meant: ViewData there is not [ViewData].
        var types = Types.Value.Where(type => !inExpression || !type.Value.Attribute)
            .Select(type => KeyValuePair.Create(type.Key, type.Value.Namespaces)).ToList();
        List<KeyValuePair<string, SortedSet<string>>> Find(Func<string, bool> matches)
            => types.Where(type => matches(type.Key)).ToList();

        // Lower-case names are variables, which only the project itself can explain.
        if (name.Length < 3 || !char.IsUpper(name[0])) return null;

        var exact = Find(candidate => candidate == name);
        if (exact.Count > 0)
        {
            var namespaces = exact.SelectMany(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToList();
            return namespaces.Contains(searched) || namespaces.Count > 3 ? null
                : $"{name} is in {string.Join(" or ", namespaces)}. Add the matching using line";
        }

        var close = Find(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
        // Longer names have room for a typing mistake without matching something unrelated.
        if (close.Count == 0 && name.Length >= 10)
            close = Find(candidate => candidate[0] == name[0] && Math.Abs(candidate.Length - name.Length) <= 1
                && IsOneEditApart(candidate, name));
        if (close.Count != 1 || close[0].Value.Count > 3) return null;
        return $"there is no {name} in .NET, but there is {close[0].Key} in {string.Join(" or ", close[0].Value)}. Correct the spelling";
    }

    internal static bool IsOneEditApart(string left, string right)
    {
        if (left.Length > right.Length) (left, right) = (right, left);
        var start = 0;
        while (start < left.Length && left[start] == right[start]) start++;
        return left.Length == right.Length
            ? left.AsSpan(Math.Min(start + 1, left.Length)).SequenceEqual(right.AsSpan(Math.Min(start + 1, right.Length)))
            : right.Length - left.Length == 1 && left.AsSpan(start).SequenceEqual(right.AsSpan(start + 1));
    }

    private static Dictionary<string, (SortedSet<string> Namespaces, bool Attribute)> ReadTypes()
    {
        var types = new Dictionary<string, (SortedSet<string> Namespaces, bool Attribute)>(StringComparer.Ordinal);
        foreach (var file in ReferenceFiles())
        {
            try
            {
                using var stream = File.OpenRead(file);
                using var assembly = new PEReader(stream);
                if (!assembly.HasMetadata) continue;
                var metadata = assembly.GetMetadataReader();
                foreach (var handle in metadata.TypeDefinitions)
                {
                    var type = metadata.GetTypeDefinition(handle);
                    if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
                    var name = metadata.GetString(type.Name).Split('`')[0];
                    var attribute = name.EndsWith(AttributeSuffix, StringComparison.Ordinal) && name.Length > AttributeSuffix.Length;
                    if (attribute) name = name[..^AttributeSuffix.Length];
                    var known = types.TryGetValue(name, out var entry);
                    types[name] = entry = (known ? entry.Namespaces : new SortedSet<string>(StringComparer.Ordinal),
                        attribute && (!known || entry.Attribute));
                    entry.Namespaces.Add(metadata.GetString(type.Namespace));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                // A file that cannot be read only means fewer hints.
            }
        }
        return types;
    }

    /// <summary>The newest installed .NET and ASP.NET Core reference files, or the runtime's own.</summary>
    private static IEnumerable<string> ReferenceFiles()
    {
        try
        {
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            if (runtime.Parent?.Parent?.Parent is not { } root) return [];
            return new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" }.SelectMany(name =>
            {
                var pack = Newest(Path.Combine(root.FullName, "packs", name + ".Ref"));
                var folder = pack is null ? null : Newest(Path.Combine(pack, "ref"));
                folder ??= Newest(Path.Combine(root.FullName, "shared", name));
                return folder is null ? [] : Directory.GetFiles(folder, "*.dll");
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? Newest(string directory)
        => !Directory.Exists(directory) ? null : Directory.GetDirectories(directory)
            .OrderBy(path => Version.TryParse(Path.GetFileName(path).Replace("net", "").Split('-')[0], out var version) ? version : new Version())
            .LastOrDefault();

    [GeneratedRegex(@"error CS(?:0246: [^'\n]*'(?<name>\w+)(?:<[^'\n]*>)?'|0103: [^'\n]*'(?<name>\w+)'|0234: [^'\n]*'(?<name>\w+)(?:<[^'\n]*>)?'[^'\n]*'(?<space>[\w.]+)'|1061: '(?<nullable>[\w.]+)\?'[^'\n]*'(?<member>\w+)')")]
    private static partial Regex ErrorRegex();
}

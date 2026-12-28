using System.Globalization;
using System.Text;

namespace Noah.Cli;

/// <summary>Text from a tool call's arguments. <see cref="Complete"/> is false while it is still arriving.</summary>
internal readonly record struct PartialText(string Value, bool Complete);

/// <summary>
/// Reads the top-level text values from tool arguments that may stop anywhere,
/// so a file can be shown while the model is still writing it.
/// </summary>
internal static class PartialToolArguments
{
    public static IReadOnlyDictionary<string, PartialText> ReadStrings(string json)
    {
        var values = new Dictionary<string, PartialText>(StringComparer.Ordinal);
        var i = 0;
        SkipSpace(json, ref i);
        if (i >= json.Length || json[i++] != '{') return values;

        while (true)
        {
            while (i < json.Length && (char.IsWhiteSpace(json[i]) || json[i] == ',')) i++;
            if (i >= json.Length || json[i] != '"') return values;
            var name = ReadString(json, ref i);
            SkipSpace(json, ref i);
            if (!name.Complete || i >= json.Length || json[i++] != ':') return values;
            SkipSpace(json, ref i);
            if (i >= json.Length) return values;
            if (json[i] == '"') values[name.Value] = ReadString(json, ref i);
            else SkipValue(json, ref i);
        }
    }

    private static void SkipSpace(string json, ref int i)
    {
        while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
    }

    /// <summary>Moves past a number, literal, array or object.</summary>
    private static void SkipValue(string json, ref int i)
    {
        var depth = 0;
        while (i < json.Length)
        {
            var c = json[i];
            if (c == '"')
            {
                ReadString(json, ref i);
                continue;
            }
            if (depth == 0 && (c is ',' or '}')) return;
            if (c is '{' or '[') depth++;
            else if (c is '}' or ']') depth--;
            i++;
        }
    }

    private static PartialText ReadString(string json, ref int i)
    {
        var text = new StringBuilder();
        i++; // The opening quote.
        while (i < json.Length)
        {
            var c = json[i];
            if (c == '"')
            {
                i++;
                return new(text.ToString(), true);
            }
            if (c != '\\')
            {
                text.Append(c);
                i++;
                continue;
            }

            // An escape that has only partly arrived is left for next time.
            var length = i + 1 < json.Length && json[i + 1] == 'u' ? 6 : 2;
            if (i + length > json.Length) break;
            if (length == 6)
            {
                if (ushort.TryParse(json.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                    text.Append((char)code);
            }
            else
            {
                text.Append(json[i + 1] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'b' => '\b',
                    'f' => '\f',
                    var other => other,
                });
            }
            i += length;
        }

        i = json.Length;
        // The other half of an emoji may still be on its way.
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text.Length--;
        return new(text.ToString(), false);
    }
}

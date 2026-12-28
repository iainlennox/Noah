using System.Text;
using System.Text.RegularExpressions;

namespace Noah.Extensions.Builtin.Tasks;

/// <summary>
/// One tick-box task in a Markdown file. <see cref="Key"/> identifies it across
/// re-reads: its number when the file gives one, otherwise its text.
/// </summary>
public sealed record TaskItem(string Id, string Key, string Title, string Text, bool Done, int Line);

/// <summary>
/// Reads and ticks the tasks in a Markdown file. When any tick box carries a
/// number ("- [ ] **1.2** ..." or "- [ ] 3. ..."), only numbered ones are tasks, so
/// acceptance lists beside them are left alone. Otherwise every tick box is a task.
/// </summary>
public static partial class TaskFile
{
    private const int MaxTitleLength = 120;

    [GeneratedRegex(@"^(?<indent>[ \t]*)[-*+][ \t]+\[(?<mark>[ xX])\][ \t]+(?<body>\S.*)$")]
    private static partial Regex TickBox();

    // A bare "3 tests pass" is not a number: it needs bold, a dot inside, or punctuation after.
    [GeneratedRegex(@"^(?:\*\*(?:Task[ ]+)?(?<id>\d+(?:\.\d+)*)[.):]?\*\*[.):]?|(?:Task[ ]+)?(?<id>\d+(?:\.\d+)+)[.):]?|(?:Task[ ]+)?(?<id>\d+)[.):])[ \t]+(?<text>\S.*)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex Numbered();

    private const int MaxRulesLength = 4_000;

    [GeneratedRegex(@"^(?<level>#{1,6})[ \t]+(?:\d+(?:\.\d+)*[.):]?[ \t]+)?(?<title>\S.*?)[ \t#]*$")]
    private static partial Regex Heading();

    // Rules about doing the work, not about the product: "Business rules" must not match.
    [GeneratedRegex(@"^(?:(?:general|working|ground|project)[ ]+)?(?:rules|instructions|guidelines|conventions)(?:[ ]+for[ ].*(?:task|agent|model|work).*)?$|^how to (?:work|use)\b.*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RulesTitle();

    private sealed record Box(int Line, string Body, string? Number, string Text, bool Done);

    public static IReadOnlyList<TaskItem> Read(string path) => Parse(File.ReadAllText(path));

    public static IReadOnlyList<TaskItem> Parse(string markdown)
    {
        var lines = markdown.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var boxes = FindBoxes(lines);
        var numbered = boxes.Where(box => box.Number is not null).ToList();
        var usesNumbers = numbered.Count > 0;
        if (usesNumbers) boxes = numbered;

        // Numbering that restarts per section cannot identify a task, so count instead.
        var uniqueNumbers = usesNumbers
            && boxes.Select(box => box.Number).Distinct(StringComparer.Ordinal).Count() == boxes.Count;

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var items = new List<TaskItem>(boxes.Count);
        foreach (var box in boxes)
        {
            var id = uniqueNumbers ? box.Number! : (items.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var key = id;
            if (!uniqueNumbers)
            {
                var occurrence = seen[box.Body] = seen.GetValueOrDefault(box.Body) + 1;
                key = occurrence == 1 ? box.Body : $"{box.Body}#{occurrence}";
            }
            items.Add(new TaskItem(id, key, ShortTitle(box.Text), box.Text, box.Done, box.Line + 1));
        }
        return items;
    }

    /// <summary>Changes only the mark of one task. Returns false when the task is no longer in the file.</summary>
    public static bool SetDone(string path, string key, bool done)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        var item = Parse(text).FirstOrDefault(task => task.Key == key);
        if (item is null) return false;
        if (item.Done == done) return true;

        var lineStart = 0;
        for (var line = 1; line < item.Line; line++) lineStart = text.IndexOf('\n', lineStart) + 1;
        var mark = text.IndexOf('[', lineStart) + 1;
        text = string.Concat(text.AsSpan(0, mark), done ? "x" : " ", text.AsSpan(mark + 1));

        var temporary = path + ".noah-tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom));
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    public static string ReadRules(string path) => ParseRules(File.ReadAllText(path));

    /// <summary>
    /// The sections that say how to do the work, such as "Rules for every task", or an empty
    /// string. A section that holds tick boxes is the task list itself and is left out.
    /// </summary>
    public static string ParseRules(string markdown)
    {
        var lines = markdown.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var boxes = FindBoxes(lines).Select(box => box.Line).ToList();
        var headings = FindHeadings(lines);
        var rules = new List<string>();
        var end = 0;
        for (var index = 0; index < headings.Count; index++)
        {
            var (line, level, title) = headings[index];
            // A matching heading inside a section already taken came with it.
            if (line < end || !RulesTitle().IsMatch(title.TrimEnd(':'))) continue;
            var next = headings.Skip(index + 1).FirstOrDefault(heading => heading.Level <= level);
            var stop = next.Level == 0 ? lines.Length : next.Line;
            if (boxes.Any(box => box > line && box < stop)) continue;
            end = stop;
            var body = string.Join('\n', lines[(line + 1)..stop]).Trim();
            if (body.Length > 0) rules.Add(body);
        }

        var text = string.Join("\n\n", rules);
        if (text.Length <= MaxRulesLength) return text;
        var cut = text.LastIndexOf('\n', MaxRulesLength);
        return text[..(cut > 0 ? cut : MaxRulesLength)].TrimEnd() + "\n(The rules continue in the file. Read the rest there.)";
    }

    private static List<(int Line, int Level, string Title)> FindHeadings(string[] lines)
    {
        var headings = new List<(int, int, string)>();
        string? fence = null;
        for (var index = 0; index < lines.Length; index++)
        {
            if (InFence(lines[index], ref fence)) continue;
            var match = Heading().Match(lines[index]);
            if (match.Success) headings.Add((index, match.Groups["level"].Length, match.Groups["title"].Value));
        }
        return headings;
    }

    /// <summary>Whether a line opens, closes or is inside a fenced code block.</summary>
    private static bool InFence(string line, ref string? fence)
    {
        var trimmed = line.TrimStart();
        if (fence is not null)
        {
            if (trimmed.StartsWith(fence, StringComparison.Ordinal)) fence = null;
            return true;
        }
        if (trimmed.StartsWith("```", StringComparison.Ordinal)) fence = "```";
        else if (trimmed.StartsWith("~~~", StringComparison.Ordinal)) fence = "~~~";
        return fence is not null;
    }

    private static List<Box> FindBoxes(string[] lines)
    {
        var boxes = new List<Box>();
        string? fence = null;
        for (var index = 0; index < lines.Length; index++)
        {
            if (InFence(lines[index], ref fence)) continue;

            var match = TickBox().Match(lines[index]);
            if (!match.Success) continue;
            var body = match.Groups["body"].Value.Trim();
            var number = Numbered().Match(body);
            var first = number.Success ? number.Groups["text"].Value : body;
            boxes.Add(new Box(
                index,
                body,
                number.Success ? number.Groups["id"].Value : null,
                WithContinuation(first, lines, index, match.Groups["indent"].Length),
                match.Groups["mark"].Value != " "));
        }
        return boxes;
    }

    /// <summary>Adds the indented lines that belong to a task, stopping at the next numbered task.</summary>
    private static string WithContinuation(string first, string[] lines, int index, int indent)
    {
        var text = new StringBuilder(first);
        for (var next = index + 1; next < lines.Length; next++)
        {
            var line = lines[next];
            if (string.IsNullOrWhiteSpace(line)) break;
            if (line.Length - line.TrimStart().Length <= indent) break;
            var box = TickBox().Match(line);
            if (box.Success && Numbered().IsMatch(box.Groups["body"].Value)) break;
            var trimmed = line.Trim();
            var isListItem = trimmed.StartsWith("- ", StringComparison.Ordinal)
                || trimmed.StartsWith("* ", StringComparison.Ordinal);
            text.Append(isListItem ? "\n" : " ").Append(trimmed);
        }
        return text.ToString();
    }

    private static string ShortTitle(string text)
    {
        var line = text.Split('\n')[0].Replace("`", string.Empty).Replace("**", string.Empty);
        var sentenceEnd = line.IndexOf(". ", StringComparison.Ordinal);
        if (sentenceEnd > 0) line = line[..sentenceEnd];
        line = line.TrimEnd('.', ' ');
        return line.Length <= MaxTitleLength ? line : line[..MaxTitleLength].TrimEnd() + "\u2026";
    }
}

using System.Text;
using System.Text.Json;
using Noah.Sdk.Json;
using Noah.Sdk.Session;

namespace Noah.Core.Sessions;

/// <summary>
/// Serializes a session tree into portable formats (raw JSON mirror of the tree,
/// or a standalone HTML transcript) for sharing and collaborative debugging.
/// </summary>
public static class SessionExporter
{
    public static string ToJson(SessionTree tree) => tree.Serialize();

    public static string ToHtml(SessionTree tree)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html><head><meta charset=\"utf-8\" />");
        sb.AppendLine("<style>body{font-family:'Segoe UI',system-ui,sans-serif;max-width:900px;margin:2rem auto;padding:0 1rem;color:#ddd;background:#14171c;}h1{font-size:1.4rem;}.branch{color:#8ab4f8}.role{font-weight:600}.system{color:#9aa0a6}.user{color:#e0e0e0}.assistant{color:#a7d8a7}.tool{color:#f0cc9a}.toolcall{border:1px solid #333;padding:.4rem .6rem;border-radius:6px;margin:.3rem 0;background:#1c2027;font-family:monospace;font-size:.85rem}pre{white-space:pre-wrap;word-break:break-word;font-family:inherit}</style></head><body>");
        sb.Append("<h1>Noah session transcript</h1>");
        sb.Append("<p id=\"meta\"></p>");

        var nodes = tree.AllNodes();
        sb.AppendLine("<script type=\"application/json\" id=\"iri-tree-data\">");
        sb.Append(tree.Serialize());
        sb.AppendLine("</script>");
        sb.AppendLine("<h2>Active path</h2><div id=\"path\"></div><h2>Full tree</h2>");

        foreach (var node in nodes)
        {
            sb.AppendLine($"<section id=\"node-{node.Id}\" style=\"margin-left:{Depth(tree, node.Id)}em\">");
            if (node.BranchLabel is not null)
                sb.AppendLine($"<div class=\"branch\">&#9500; {System.Net.WebUtility.HtmlEncode(node.BranchLabel)}</div>");
            foreach (var message in tree.TurnOf(node.Id))
            {
                var role = message.Role.ToString().ToLowerInvariant();
                sb.AppendLine($"<div class=\"role {role}\">{role}</div>");
                var content = message.Content ?? "";
                if (message.ToolCalls is { Count: > 0 })
                {
                    foreach (var call in message.ToolCalls)
                        sb.AppendLine($"<div class=\"toolcall\">&#128295; {System.Net.WebUtility.HtmlEncode(call.Name)}({call.ArgumentsJson})</div>");
                }
                sb.AppendLine($"<pre>{System.Net.WebUtility.HtmlEncode(content)}</pre>");
            }
            sb.AppendLine("</section>");
        }

        // Rehydrate the active path client-side from the embedded JSON.
        sb.AppendLine("""
        <script>
        const data = JSON.parse(document.getElementById('iri-tree-data').textContent);
        const nodes = new Map(data.nodes.map(n => [n.id, n]));
        let cur = data.current;
        for (let id = data.current; nodes.has(id); id = nodes.get(id).parentId) {
          cur = id;
        }
        let path = [];
        let node = nodes.get(cur);
        while (node) { path.unshift(node.id); node = node.parentId ? nodes.get(node.parentId) : null; }
        document.getElementById('path').textContent = path.join(' / ');
        const ids = new Set(path);
        document.querySelectorAll('section').forEach(s => s.style.display = ids.has(s.id.replace('node-','')) ? '' : 'none');
        document.querySelectorAll('.branch').forEach(b => b.style.display = '');
        </script>
        """);
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static int Depth(SessionTree tree, Guid nodeId)
    {
        var depth = 0;
        var current = nodeId;
        while (true)
        {
            var parent = tree.ParentOf(current);
            if (parent is null) return depth;
            depth++;
            current = parent.Value;
        }
    }
}
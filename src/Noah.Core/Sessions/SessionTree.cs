using Noah.Sdk.Json;
using Noah.Sdk.Models;
using Noah.Sdk.Session;

namespace Noah.Core.Sessions;

/// <summary>
/// Hierarchical conversation store. Every turn is a node in a tree; branching
/// navigates to a historical node and continues from there, preserving siblings.
/// </summary>
public sealed class SessionTree
{
    private sealed class Node
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid? ParentId { get; set; }
        public string? BranchLabel { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public List<ChatMessage> Messages { get; set; } = new();
    }

    private readonly Dictionary<Guid, Node> _nodes = new();
    private Guid _current;

    public SessionTree()
    {
        var root = new Node();
        _nodes[root.Id] = root;
        _current = root.Id;
    }

    public Guid CurrentId => _current;

    public Guid RootId => _nodes.First(kv => kv.Value.ParentId is null).Key;

    public int NodeCount => _nodes.Count;

    /// <summary>Discards all conversation branches and creates a fresh root node.</summary>
    public void Reset()
    {
        _nodes.Clear();
        var root = new Node();
        _nodes[root.Id] = root;
        _current = root.Id;
    }

    /// <summary>Navigates to a historical node so the next append forks a new path.</summary>
    public Guid Branch(Guid nodeId, string? branchLabel = null)
    {
        if (!_nodes.TryGetValue(nodeId, out var node))
            throw new KeyNotFoundException($"No session node '{nodeId}'.");
        if (branchLabel is not null) node.BranchLabel = branchLabel;
        _current = nodeId;
        return nodeId;
    }

    /// <summary>Appends a turn as a child of the current node and makes it current.</summary>
    public Guid AppendTurn(IReadOnlyList<ChatMessage> turn, string? branchLabel = null)
    {
        var node = new Node { ParentId = _current, BranchLabel = branchLabel };
        node.Messages.AddRange(turn);
        _nodes[node.Id] = node;
        _current = node.Id;
        return node.Id;
    }

    /// <summary>Adds messages to an existing turn, such as the steps of one still running.</summary>
    public void ExtendTurn(Guid nodeId, IEnumerable<ChatMessage> messages)
    {
        // A new list, so a reader on another thread never sees one change under it.
        var node = _nodes[nodeId];
        node.Messages = [.. node.Messages, .. messages];
    }

    /// <summary>Flattens the active path (root to current) into a message stream.</summary>
    public IReadOnlyList<ChatMessage> Linearize()
    {
        var flat = new List<ChatMessage>();
        foreach (var id in PathToRoot())
            if (_nodes[id].Messages.Count > 0)
                flat.AddRange(_nodes[id].Messages);
        return flat;
    }

    public IReadOnlyList<TreeNodeInfo> AllNodes()
        => _nodes.Values
            .OrderBy(n => n.CreatedAtUtc)
            .Select(n => new TreeNodeInfo(n.Id, n.ParentId, n.BranchLabel, n.Messages.Count, n.CreatedAtUtc))
            .ToList();

    public string? BranchLabelOf(Guid nodeId)
        => _nodes.TryGetValue(nodeId, out var n) ? n.BranchLabel : null;

    public Guid? ParentOf(Guid nodeId)
        => _nodes.TryGetValue(nodeId, out var n) ? n.ParentId : null;

    public IReadOnlyList<ChatMessage> TurnOf(Guid nodeId)
        => _nodes.TryGetValue(nodeId, out var n) ? n.Messages : Array.Empty<ChatMessage>();

    private IReadOnlyList<Guid> PathToRoot()
    {
        var path = new List<Guid>();
        var node = _nodes[_current];
        path.Add(node.Id);
        while (node.ParentId is { } parentId && _nodes.TryGetValue(parentId, out var parent))
        {
            path.Add(parent.Id);
            node = parent;
        }
        path.Reverse();
        return path;
    }

    private sealed class TreeDto
    {
        public int Version { get; set; } = 1;
        public Guid Current { get; set; }
        public List<NodeDto> Nodes { get; set; } = new();
    }

    private sealed class NodeDto
    {
        public Guid Id { get; set; }
        public Guid? ParentId { get; set; }
        public string? BranchLabel { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public List<ChatMessage> Messages { get; set; } = new();
    }

    public string Serialize()
    {
        var dto = new TreeDto
        {
            Current = _current,
            Nodes = _nodes.Values.Select(n => new NodeDto
            {
                Id = n.Id,
                ParentId = n.ParentId,
                BranchLabel = n.BranchLabel,
                CreatedAtUtc = n.CreatedAtUtc,
                Messages = n.Messages,
            }).ToList(),
        };
        return NoahJson.Serialize(dto);
    }

    public static SessionTree Deserialize(string json)
    {
        var dto = NoahJson.Deserialize<TreeDto>(json)
            ?? throw new InvalidDataException("Session tree file was empty or invalid.");

        var tree = new SessionTree();
        tree._nodes.Clear();
        foreach (var n in dto.Nodes)
        {
            tree._nodes[n.Id] = new Node
            {
                Id = n.Id,
                ParentId = n.ParentId,
                BranchLabel = n.BranchLabel,
                CreatedAtUtc = n.CreatedAtUtc,
                Messages = n.Messages,
            };
        }
        if (!tree._nodes.ContainsKey(dto.Current))
            throw new InvalidDataException("Session tree references an unknown current node.");
        tree._current = dto.Current;
        return tree;
    }
}

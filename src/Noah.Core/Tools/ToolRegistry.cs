using Noah.Sdk.Tools;

namespace Noah.Core.Tools;

/// <summary>
/// Name-keyed store of registered tools. Also plays the role of the
/// <see cref="IToolRegistrar"/> handed to extensions.
/// </summary>
public sealed class ToolRegistry : IToolRegistrar
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);

    public void Register(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.Schema.Name] = tool;
    }

    public bool Unregister(string name) => _tools.Remove(name);

    public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);

    public IReadOnlyList<ITool> All => _tools.Values.OrderBy(t => t.Schema.Name).ToList();

    /// <summary>
    /// Keeps tools registered and callable without describing them to the model, whose
    /// context every description takes up on every request.
    /// </summary>
    public void SetHidden(IEnumerable<string> names, bool hidden)
    {
        if (hidden) _hidden.UnionWith(names);
        else _hidden.ExceptWith(names);
    }

    /// <summary>The tools the model is told about.</summary>
    public IReadOnlyList<ToolSchema> Schemas
        => All.Where(t => !_hidden.Contains(t.Schema.Name)).Select(t => t.Schema).ToList();
}
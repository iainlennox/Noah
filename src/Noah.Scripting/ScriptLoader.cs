using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Noah.Sdk.Extensions;
using Noah.Sdk.Hooks;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Scripting;

/// <summary>
/// Globals exposed to a <c>.csx</c> script. The loader sets <see cref="Current"/>
/// before running a script so the script can reach the harness through
/// <c>ScriptGlobals.Current</c> in a way that is not tied to Roslyn's implicit
/// globals variable naming. Example: <c>ScriptGlobals.Current.AddTool(new MyTool());</c>
/// </summary>
public sealed class ScriptGlobals
{
    /// <summary>The script currently being loaded, or null when idle.</summary>
    public static ScriptGlobals? Current { get; private set; }

    private readonly ExtensionContext _context;

    public ScriptGlobals(ExtensionContext context)
    {
        _context = context;
    }

    public string WorkingDirectory => _context.WorkingDirectory;

    public IUserInterface Ui => _context.UserInterface;

    public void AddTool(ITool tool) => _context.Tools.Register(tool);

    public bool RemoveTool(string name) => _context.Tools.Unregister(name);

    public void OnToolCall(Func<ToolCallArgs, CancellationToken, Task<ToolCallArgs>> handler)
        => _context.Hooks.OnToolCall((args, ct) => handler(args, ct));

    public void OnToolResult(Func<ToolResultArgs, CancellationToken, Task<ToolResultArgs>> handler)
        => _context.Hooks.OnToolResult((args, ct) => handler(args, ct));

    internal void Activate() => Current = this;

    internal void Deactivate() => Current = null;
}

/// <summary>
/// Loads <c>*.csx</c> extension scripts from a directory into an extension
/// context (the C# scripting counterpart of the "TypeScript runtime modules"
/// from the spec).
/// </summary>
public sealed class ScriptLoader
{
    public async Task<IReadOnlyList<string>> LoadDirectoryAsync(
        string directory,
        ExtensionContext context,
        CancellationToken ct = default)
    {
        var loaded = new List<string>();
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return loaded;
        foreach (var file in Directory.EnumerateFiles(directory, "*.csx", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            await LoadAsync(file, context, ct).ConfigureAwait(false);
            loaded.Add(Path.GetFileName(file));
        }
        return loaded;
    }

    public async Task LoadAsync(string path, ExtensionContext context, CancellationToken ct = default)
    {
var code = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var globals = new ScriptGlobals(context);
        globals.Activate();
        try
        {
            var script = CSharpScript.Create(code, CreateOptions(), typeof(ScriptGlobals));
            await script.RunAsync(globals, ct).ConfigureAwait(false);
        }
        finally
        {
            globals.Deactivate();
        }
    }

    private static ScriptOptions CreateOptions()
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(p));

        return ScriptOptions.Default
            .WithReferences(refs)
            .WithImports(
                "System",
                "System.Text.Json",
                "System.Threading.Tasks",
                "Noah.Scripting",
                "Noah.Sdk.Models",
                "Noah.Sdk.Tools",
                "Noah.Sdk.Hooks",
                "Noah.Sdk.Agent",
                "Noah.Sdk.UI");
    }
}
using Noah.Sdk.Extensions;

namespace Noah.Extensions.Builtin;

/// <summary>
/// The default extension assembly shipped with the harness: shell execution,
/// filesystem primitives and opt-in editor review. Demonstrates the IExtension contract.
/// </summary>
public sealed class BuiltinExtension : IExtension
{
    public string Name => "builtin";

    public string Description => "Shell, filesystem and VS Code review tools.";

    public void Initialize(ExtensionContext context)
    {
        context.Tools.Register(new ShellExecTool());
        context.Tools.Register(new FsReadTool());
        context.Tools.Register(new FsWriteTool());
        context.Tools.Register(new FsEditTool());
        context.Tools.Register(new FsListTool());
        context.Tools.Register(new FsGlobTool());
        context.Tools.Register(new FsSearchTool());
        context.Tools.Register(new VsCodeReviewTool());
    }
}

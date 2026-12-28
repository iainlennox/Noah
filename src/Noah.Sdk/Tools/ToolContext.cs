using Noah.Sdk.UI;

namespace Noah.Sdk.Tools;

/// <summary>
/// Ambient services handed to a tool while it runs. Extends the process access
/// model: tools run in the identity and containment of the host process.
/// </summary>
public sealed class ToolContext
{
    public required IServiceProvider Services { get; init; }

    public required IUserInterface UserInterface { get; init; }

    public required string WorkingDirectory { get; init; }
}
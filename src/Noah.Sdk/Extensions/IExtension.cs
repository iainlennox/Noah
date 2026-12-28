using Noah.Sdk.Hooks;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Sdk.Extensions;

/// <summary>
/// An extension package. Extensions register tools and hooks during
/// <see cref="Initialize"/> and may keep state for their lifetime.
/// </summary>
public interface IExtension
{
    string Name { get; }

    string Description { get; }

    void Initialize(ExtensionContext context);
}

public sealed class ExtensionContext
{
    public required IToolRegistrar Tools { get; init; }

    public required IHookRegistrar Hooks { get; init; }

    public required IUserInterface UserInterface { get; init; }

    public required IServiceProvider Services { get; init; }

    public required string WorkingDirectory { get; init; }
}
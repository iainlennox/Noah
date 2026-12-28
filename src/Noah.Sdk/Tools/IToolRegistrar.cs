namespace Noah.Sdk.Tools;

/// <summary>
/// Registration surface given to extensions so they can publish tools without
/// coupling to the concrete registry implementation.
/// </summary>
public interface IToolRegistrar
{
    void Register(ITool tool);

    bool Unregister(string name);
}
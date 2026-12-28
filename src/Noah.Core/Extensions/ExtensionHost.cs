using System.Reflection;
using Noah.Sdk.Extensions;

namespace Noah.Core.Extensions;

/// <summary>
/// Loads extension assemblies (<c>*.dll</c> implementing <see cref="IExtension"/>)
/// from directories and initializes them against an extension context.
/// </summary>
public sealed class ExtensionHost
{
    private readonly List<IExtension> _extensions = new();

    public IReadOnlyList<IExtension> LoadedExtensions => _extensions;

    public void LoadDirectory(string directory, ExtensionContext context)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
            LoadAssembly(dll, context);
    }

    public IExtension? LoadAssembly(string assemblyPath, ExtensionContext context)
    {
        var asm = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        foreach (var type in asm.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface) continue;
            if (!typeof(IExtension).IsAssignableFrom(type)) continue;
            if (Activator.CreateInstance(type) is not IExtension extension) continue;
            extension.Initialize(context);
            _extensions.Add(extension);
            return extension;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var extension in _extensions)
            if (extension is IDisposable d) d.Dispose();
        _extensions.Clear();
    }
}
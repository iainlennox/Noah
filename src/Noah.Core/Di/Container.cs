namespace Noah.Core.Di;

/// <summary>
/// Minimal service container. Keeps the harness free of host-framework
/// dependencies while still letting extensions and tools resolve services.
/// </summary>
public sealed class Container : IServiceProvider, IDisposable
{
    private readonly Dictionary<Type, Func<IServiceProvider, object>> _factories = new();
    private readonly List<IDisposable> _owned = new();

    public void Register<T>(Func<IServiceProvider, T> factory) where T : class
        => _factories[typeof(T)] = s => factory(s);

    public void RegisterSingleton<T>(Func<IServiceProvider, T> factory) where T : class
        => _factories[typeof(T)] = s =>
        {
            var instance = factory(s);
            if (instance is IDisposable disposable)
                lock (_owned) { _owned.Add(disposable); }
            return instance;
        };

    public void RegisterInstance<T>(T instance) where T : class
        => _factories[typeof(T)] = _ => instance;

    public T Get<T>() where T : class
        => GetService(typeof(T)) is T service
            ? service
            : throw new InvalidOperationException($"Service '{typeof(T).Name}' is not registered.");

    public object? GetService(Type serviceType)
    {
        if (_factories.TryGetValue(serviceType, out var factory)) return factory(this);
        if (serviceType == typeof(IServiceProvider)) return this;
        return null;
    }

    public void Dispose()
    {
        lock (_owned)
        {
            foreach (var d in _owned) d.Dispose();
            _owned.Clear();
        }
    }
}
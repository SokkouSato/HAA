namespace Haa.Core.Formation;

/// <summary>
/// Provides shared, lazily loaded access to <see cref="FormationCatalog"/> with explicit invalidation.
/// </summary>
public interface ICharacterCatalogService
{
    bool IsLoaded { get; }
    event Action? CatalogInvalidated;

    FormationCatalog GetCatalog();
    void Invalidate();
}

/// <summary>
/// Thread-safe lazy cache over <see cref="FormationCatalog"/>. Concurrent first callers trigger
/// exactly one underlying catalog load until <see cref="Invalidate"/> is called.
/// </summary>
public sealed class CharacterCatalogService : ICharacterCatalogService
{
    private readonly string _loaderRoot;
    private readonly Func<string, FormationCatalog> _loader;
    private readonly object _sync = new();
    private FormationCatalog? _cached;

    public bool IsLoaded => Volatile.Read(ref _cached) is not null;

    public event Action? CatalogInvalidated;

    public CharacterCatalogService(string assetsDir, Func<string, FormationCatalog>? loader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsDir);

        var fullPath = Path.GetFullPath(assetsDir);
        if (loader is null)
        {
            _loaderRoot = ResolveDefaultLoaderRoot(fullPath);
            _loader = FormationCatalog.Load;
        }
        else
        {
            _loaderRoot = fullPath;
            _loader = loader;
        }
    }

    public FormationCatalog GetCatalog()
    {
        var cached = Volatile.Read(ref _cached);
        if (cached is not null)
            return cached;

        lock (_sync)
        {
            if (_cached is not null)
                return _cached;

            var loaded = _loader(_loaderRoot);
            Volatile.Write(ref _cached, loaded);
            return loaded;
        }
    }

    public void Invalidate()
    {
        Action? handler;
        lock (_sync)
        {
            Volatile.Write(ref _cached, null);
            handler = CatalogInvalidated;
        }

        handler?.Invoke();
    }

    private static string ResolveDefaultLoaderRoot(string fullPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        if (string.Equals(Path.GetFileName(trimmed), "assets", StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(Path.Combine(trimmed, "assets")) &&
            (Directory.Exists(Path.Combine(trimmed, "index")) || Directory.Exists(Path.Combine(trimmed, "resource"))))
        {
            var parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(parent))
                return parent;
        }

        return fullPath;
    }
}

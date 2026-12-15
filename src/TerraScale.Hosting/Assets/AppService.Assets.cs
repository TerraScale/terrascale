namespace TerraScale.Hosting;

public sealed record AppAssetsAbsent;
public readonly union AppAssetResult(AppAsset, AppAssetsAbsent, HostingError);

public sealed partial class AppService
{
    private readonly AppAssetCache assetCache = new();

    public async ValueTask<AppAssetResult> GetAssetAsync(AppKey key, string version, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await ReadAssetsAsync(key, version, ct) switch
        {
            AppAssetSet { IsEmpty: true } => new AppAssetsAbsent(),
            AppAssetSet set when AppAssets.IsValidPath(path) && set.Find(path) is { } asset => asset,
            AppAssetSet => HostingError.Missing(),
            AppAssetsAbsent absent => absent,
            HostingError error => error,
        };
    }

    public async ValueTask<string?> BrowserEntryAsync(AppKey key, string version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await ReadAssetsAsync(key, version, ct) is AppAssetSet set && set.Find(AppAssets.Entry) is not null
            ? AppAssets.Url(version, AppAssets.Entry)
            : null;
    }

    private async ValueTask<AssetSetResult> ReadAssetsAsync(AppKey key, string version, CancellationToken ct)
    {
        if (!AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(version))
        {
            return new AppAssetsAbsent();
        }

        return await catalog.GetAsync(key, ct) switch
        {
            AppRecord record when record.Releases.Any(release => release.Version == version) =>
                assetCache.Find(key, version) is { } cached ? cached : await LoadAssetsAsync(key, version, ct),
            AppRecord or HostingError { Status: 404 } => new AppAssetsAbsent(),
            HostingError error => error,
        };
    }

    private async ValueTask<AssetSetResult> LoadAssetsAsync(AppKey key, string version, CancellationToken ct) =>
        await bundles.GetAsync(key, version, ct) switch
        {
            byte[] component => assetCache.Add(key, version, AppAssets.Read(component) ?? AppAssetSet.None),
            HostingError { Status: 404 } => new AppAssetsAbsent(),
            HostingError error => error,
        };

    private readonly union AssetSetResult(AppAssetSet, AppAssetsAbsent, HostingError);
}

internal sealed class AppAssetCache
{
    private const int Capacity = 16;
    private const long MaxBytes = 4L * HostingLimits.MaxComponentBytes;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Id, AppAssetSet Set)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Id, AppAssetSet Set)> _order = new();
    private long _bytes;

    public AppAssetSet? Find(AppKey key, string version)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(Id(key, version), out var node))
            {
                return null;
            }

            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Set;
        }
    }

    public AppAssetSet Add(AppKey key, string version, AppAssetSet set)
    {
        var id = Id(key, version);
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var existing))
            {
                return existing.Value.Set;
            }
            if (set.Bytes > MaxBytes)
            {
                return set;
            }

            _entries[id] = _order.AddFirst((id, set));
            _bytes += set.Bytes;
            while (_entries.Count > Capacity || _bytes > MaxBytes)
            {
                var last = _order.Last!;
                _order.RemoveLast();
                _entries.Remove(last.Value.Id);
                _bytes -= last.Value.Set.Bytes;
            }

            return set;
        }
    }

    private static string Id(AppKey key, string version) => $"{key.Id}/{version}";
}

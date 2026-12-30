using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed class AppRoomKnownApps : IDisposable
{
    private readonly record struct CacheEntry(bool Known, long ExpiresAt, long Epoch);

    private readonly Func<AppKey, CancellationToken, ValueTask<bool>> _check;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _lifetime;
    private readonly int _maxEntries;
    private readonly ConcurrentDictionary<AppKey, CacheEntry> _cache = new();
    private readonly IDisposable? _local;
    private readonly IDisposable? _remote;
    private long _epoch;

    private AppRoomKnownApps(
        Func<AppKey, CancellationToken, ValueTask<bool>> check,
        TimeProvider timeProvider,
        TimeSpan lifetime,
        int maxEntries,
        IDisposable? local = null,
        IDisposable? remote = null)
    {
        _check = check;
        _timeProvider = timeProvider;
        _lifetime = lifetime;
        _maxEntries = maxEntries;
        _local = local;
        _remote = remote;
    }

    public static AppRoomKnownApps From(Func<AppKey, bool> check, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new AppRoomKnownApps(
            (key, _) => ValueTask.FromResult(check(key)),
            timeProvider ?? TimeProvider.System,
            TimeSpan.Zero,
            0);
    }

    public static AppRoomKnownApps FromAsync(
        Func<AppKey, CancellationToken, ValueTask<bool>> check,
        TimeProvider timeProvider,
        RoomOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var resolved = options ?? new RoomOptions();
        return new AppRoomKnownApps(check, timeProvider, resolved.KnownAppCacheLifetime, resolved.MaxKnownAppCacheEntries);
    }

    public static AppRoomKnownApps FromCatalog(
        AppCatalog catalog,
        HostingDatabase database,
        DocumentEngine engine,
        TimeProvider timeProvider,
        RoomOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var resolved = options ?? new RoomOptions();
        AppRoomKnownApps? instance = null;
        void OnChanged(CommittedOpBatch batch)
        {
            if (batch.DatabaseKey == database.DatabaseKey
                && batch.Entries.Any(static entry => entry.Collection == HostingSchema.Apps))
            {
                instance?.Invalidate();
            }
        }

        var local = engine.AddLocalCommitListener(OnChanged);
        var remote = engine.AddRemoteApplyListener(OnChanged);
        instance = new AppRoomKnownApps(
            async (key, ct) => await catalog.GetAsync(key, ct) switch
            {
                AppRecord => true,
                HostingError => false,
            },
            timeProvider,
            resolved.KnownAppCacheLifetime,
            resolved.MaxKnownAppCacheEntries,
            local,
            remote);
        return instance;
    }

    public void Invalidate() => Interlocked.Increment(ref _epoch);

    public ValueTask<bool> IsKnownAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (!RoomValidation.IsValidAppKey(key))
        {
            return ValueTask.FromResult(false);
        }

        if (_lifetime <= TimeSpan.Zero || _maxEntries <= 0)
        {
            return _check(key, cancellationToken);
        }

        var epoch = Volatile.Read(ref _epoch);
        var now = _timeProvider.GetTimestamp();
        if (_cache.TryGetValue(key, out var entry) && entry.Epoch == epoch && now < entry.ExpiresAt)
        {
            return ValueTask.FromResult(entry.Known);
        }

        return CheckAndCacheAsync(key, epoch, cancellationToken);
    }

    private async ValueTask<bool> CheckAndCacheAsync(AppKey key, long epoch, CancellationToken cancellationToken)
    {
        var known = await _check(key, cancellationToken).ConfigureAwait(false);
        if (_cache.Count >= _maxEntries)
        {
            _cache.Clear();
        }

        var expires = _timeProvider.GetTimestamp() + (long)(_lifetime.TotalSeconds * _timeProvider.TimestampFrequency);
        _cache[key] = new CacheEntry(known, expires, epoch);
        return known;
    }

    public void Dispose()
    {
        _local?.Dispose();
        _remote?.Dispose();
    }
}

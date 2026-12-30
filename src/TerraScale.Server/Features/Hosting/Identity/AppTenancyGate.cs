using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

public readonly record struct AppTenancyAllowed;

public readonly record struct AppTenantRequired;

public readonly record struct AppFeatureOff(string Feature);

public readonly union AppTenancyOutcome(AppTenancyAllowed, AppTenantRequired, AppFeatureOff);

public sealed class AppTenancyGate : IDisposable
{
    public const int MaxCachedEntries = 4096;
    public static readonly TimeSpan PositiveLifetime = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan NegativeLifetime = TimeSpan.FromSeconds(5);

    private readonly record struct CacheKey(string ProjectId, string Feature, string TenantId);

    private enum DecisionKind
    {
        Allowed,
        TenantRequired,
        FeatureOff,
    }

    private readonly record struct CacheEntry(DecisionKind Kind, long Expires);

    private readonly FeatureGateStore _features;
    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _cache = new();
    private readonly Queue<(CacheKey Key, long Expires)> _order = new();
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private long _epoch;
    private long _cachedEpoch;

    public AppTenancyGate(FeatureGateStore features, DocumentEngine engine, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(time);

        _features = features;
        _engine = engine;
        _time = time;
        _local = engine.AddLocalCommitListener(OnBatch);
        _remote = engine.AddRemoteApplyListener(OnBatch);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
    }

    public ValueTask<AppTenancyOutcome> CheckAsync(
        AppKey key,
        AppManifest manifest,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.Tenancy is not { Required: true } tenancy)
        {
            return ValueTask.FromResult<AppTenancyOutcome>(new AppTenancyAllowed());
        }

        if (tenant is null || string.IsNullOrWhiteSpace(tenant.Id))
        {
            return ValueTask.FromResult<AppTenancyOutcome>(new AppTenantRequired());
        }

        if (!Identifiers.IsValidDocumentId(tenant.Id))
        {
            return ValueTask.FromResult<AppTenancyOutcome>(new AppTenantRequired());
        }

        var feature = string.IsNullOrWhiteSpace(tenancy.Feature) ? string.Empty : tenancy.Feature.Trim();
        var cacheKey = new CacheKey(key.ProjectId, feature, tenant.Id);
        var epoch = Volatile.Read(ref _epoch);
        if (TryGetCached(cacheKey, epoch, out var cached))
        {
            return ValueTask.FromResult(ToOutcome(cached, feature));
        }

        return EvaluateAndCacheAsync(cacheKey, epoch, cancellationToken);
    }

    private async ValueTask<AppTenancyOutcome> EvaluateAndCacheAsync(
        CacheKey cacheKey,
        long epoch,
        CancellationToken cancellationToken)
    {
        var tenantDoc = await _engine.GetDocumentAsync(
            SystemStore.SystemDb,
            SystemStore.TenantsCol,
            cacheKey.TenantId,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        switch (tenantDoc)
        {
            case StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, "project_id"), cacheKey.ProjectId, StringComparison.Ordinal)
                && !AppTenants.IsSuspended(doc):
                break;
            case StoredDocument:
            case DocumentNotFound:
                Store(cacheKey, DecisionKind.TenantRequired, epoch);
                return new AppTenantRequired();
            case CollectionNotFound:
            case EngineValidationFailure:
            case StorageFailure:
                return new AppFeatureOff(cacheKey.Feature);
        }

        if (cacheKey.Feature.Length == 0)
        {
            Store(cacheKey, DecisionKind.Allowed, epoch);
            return new AppTenancyAllowed();
        }

        var outcome = await _features.EvaluateAsync(
            cacheKey.ProjectId,
            cacheKey.Feature,
            cacheKey.TenantId,
            cancellationToken).ConfigureAwait(false);

        return outcome switch
        {
            FeatureDecision decision => CacheAndReturn(cacheKey, decision.Enabled ? DecisionKind.Allowed : DecisionKind.FeatureOff, epoch),
            SystemStorageError => new AppFeatureOff(cacheKey.Feature),
        };
    }

    private AppTenancyOutcome CacheAndReturn(CacheKey cacheKey, DecisionKind kind, long epoch)
    {
        Store(cacheKey, kind, epoch);
        return ToOutcome(kind, cacheKey.Feature);
    }

    private static AppTenancyOutcome ToOutcome(DecisionKind kind, string feature) => kind switch
    {
        DecisionKind.Allowed => new AppTenancyAllowed(),
        DecisionKind.TenantRequired => new AppTenantRequired(),
        DecisionKind.FeatureOff => new AppFeatureOff(feature),
        _ => new AppFeatureOff(feature),
    };

    private bool TryGetCached(CacheKey key, long epoch, out DecisionKind kind)
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            SyncEpochLocked(epoch);
            if (_cache.TryGetValue(key, out var entry))
            {
                if (now < entry.Expires)
                {
                    kind = entry.Kind;
                    return true;
                }

                _cache.Remove(key);
            }
        }

        kind = DecisionKind.FeatureOff;
        return false;
    }

    private void Store(CacheKey key, DecisionKind kind, long epoch)
    {
        if (Volatile.Read(ref _epoch) != epoch)
        {
            return;
        }

        var now = _time.GetTimestamp();
        var lifetime = kind == DecisionKind.Allowed ? PositiveLifetime : NegativeLifetime;
        var expires = now + (long)(lifetime.TotalSeconds * _time.TimestampFrequency);
        lock (_lock)
        {
            if (Volatile.Read(ref _epoch) != epoch)
            {
                return;
            }

            SyncEpochLocked(epoch);
            if (_cache.ContainsKey(key))
            {
                _cache[key] = new CacheEntry(kind, expires);
                _order.Enqueue((key, expires));
                return;
            }

            while (_cache.Count >= MaxCachedEntries && _order.TryDequeue(out var oldest))
            {
                if (_cache.TryGetValue(oldest.Key, out var current) && current.Expires == oldest.Expires)
                {
                    _cache.Remove(oldest.Key);
                }
            }

            if (_cache.Count >= MaxCachedEntries)
            {
                _cache.Clear();
                _order.Clear();
            }

            _cache[key] = new CacheEntry(kind, expires);
            _order.Enqueue((key, expires));
        }
    }

    private void SyncEpochLocked(long epoch)
    {
        if (_cachedEpoch == epoch)
        {
            return;
        }

        _cache.Clear();
        _order.Clear();
        _cachedEpoch = epoch;
    }

    private void OnBatch(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey != SystemStore.SystemDb)
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var collection = batch.Entries[i].Collection;
            if (collection is FeatureGateStore.Collection
                or SystemStore.TenantsCol
                or SystemStore.ProjectsCol
                or CommittedOpBatch.CollectionInvalidated)
            {
                Interlocked.Increment(ref _epoch);
                return;
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (restored.DatabaseKey == SystemStore.SystemDb)
        {
            Interlocked.Increment(ref _epoch);
        }
    }
}

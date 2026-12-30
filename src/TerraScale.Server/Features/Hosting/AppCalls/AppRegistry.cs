using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public sealed class AppRegistry : IDisposable
{
    private static readonly TimeSpan SelectionTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FeatureTtl = TimeSpan.FromSeconds(30);
    private const int MaxSelectionCacheEntries = 8192;
    private const int MaxFeatureCacheEntries = 4096;

    private readonly AppReleaseStore _releases;
    private readonly AppReleaseCache _releaseCache;
    private readonly DescribeManifestStore _descriptions;
    private readonly AppReleaseSelect _selectRelease;
    private readonly FeatureGateStore _features;
    private readonly ResolveAppLimits _resolveLimits;
    private readonly AppOrigins _origins;
    private readonly TimeProvider _time;
    private readonly string _hostingDatabaseKey;
    private readonly IDisposable _releaseSub;
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoredSub;

    private readonly ConcurrentDictionary<string, ProjectSlot> _projects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<VersionCacheKey, VersionEntry> _versions = new();
    private readonly Lock _selectionLock = new();
    private readonly Dictionary<SelectionCacheKey, SelectionCacheEntry> _selections = new();
    private readonly Lock _featureLock = new();
    private readonly Dictionary<FeatureCacheKey, FeatureCacheEntry> _featureCache = new();
    private long _selectionEpoch;
    private long _cachedSelectionEpoch;
    private long _featureEpoch;
    private long _cachedFeatureEpoch;
    private int _disposed;

    public AppRegistry(
        AppReleaseStore releases,
        AppReleaseCache releaseCache,
        DescribeManifestStore descriptions,
        AppReleaseSelect selectRelease,
        FeatureGateStore features,
        ResolveAppLimits resolveLimits,
        AppOrigins origins,
        DocumentEngine engine,
        HostingDatabase database,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(releaseCache);
        ArgumentNullException.ThrowIfNull(descriptions);
        ArgumentNullException.ThrowIfNull(selectRelease);
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(resolveLimits);
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(time);

        _releases = releases;
        _releaseCache = releaseCache;
        _descriptions = descriptions;
        _selectRelease = selectRelease;
        _features = features;
        _resolveLimits = resolveLimits;
        _origins = origins;
        _time = time;
        _hostingDatabaseKey = database.DatabaseKey;

        _releaseSub = releaseCache.Subscribe(OnReleaseChanged);
        _localSub = engine.AddLocalCommitListener(OnCommitted);
        _remoteSub = engine.AddRemoteApplyListener(OnCommitted);
        _restoredSub = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public async ValueTask<AppRegistryResult> ListAsync(
        string projectId,
        AppTenant? tenant,
        AppCaller? user,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !AppOrigins.IsValidProjectId(projectId))
        {
            return HostingError.Invalid("Invalid project ID.");
        }

        var snapshotResult = await GetProjectSnapshotAsync(projectId, cancellationToken).ConfigureAwait(false);
        var snapshot = snapshotResult switch
        {
            ProjectSnapshot ready => ready,
            HostingError => null,
        };
        if (snapshot is null)
        {
            return snapshotResult switch
            {
                HostingError error => error,
                ProjectSnapshot => HostingError.Storage(),
            };
        }

        if (snapshot.Apps.Length == 0)
        {
            return new AppRegistryList(projectId, tenant, []);
        }

        var visitor = user?.Id ?? tenant?.Id ?? string.Empty;
        var tenantId = tenant?.Id;
        var result = new List<AppRegistryEntry>(snapshot.Apps.Length);

        for (var i = 0; i < snapshot.Apps.Length; i++)
        {
            var app = snapshot.Apps[i];
            VersionEntry? versionEntry;

            if (tenant is null && visitor.Length == 0)
            {
                versionEntry = app.DefaultEntry;
            }
            else
            {
                var selected = await SelectReleaseAsync(app.Key, visitor, tenant, tenantId, cancellationToken).ConfigureAwait(false);
                if (selected is HostingError { Status: 404 })
                {
                    continue;
                }

                var lookup = selected switch
                {
                    AppReleaseLookupEntry entry => entry,
                    HostingError => null,
                };
                if (lookup is null)
                {
                    return selected switch
                    {
                        HostingError error => error,
                        AppReleaseLookupEntry => HostingError.Storage(),
                    };
                }

                if (app.DefaultEntry is not null && string.Equals(app.DefaultEntry.Version, lookup.Release.Version, StringComparison.Ordinal))
                {
                    versionEntry = app.DefaultEntry;
                }
                else
                {
                    var loaded = await GetOrLoadVersionEntryAsync(app.Key, lookup.Release, cancellationToken).ConfigureAwait(false);
                    if (loaded is HostingError)
                    {
                        continue;
                    }

                    versionEntry = loaded switch
                    {
                        VersionEntry entry => entry,
                        HostingError => null,
                    };
                }
            }

            if (versionEntry is null)
            {
                continue;
            }

            if (versionEntry.TenancyRequired && tenant is null)
            {
                continue;
            }

            if (versionEntry.TenancyFeature is { Length: > 0 } featureKey)
            {
                var enabledOutcome = await EvaluateFeatureAsync(projectId, featureKey, tenantId, cancellationToken).ConfigureAwait(false);
                if (enabledOutcome is HostingError featureError)
                {
                    return featureError;
                }

                var enabled = enabledOutcome switch
                {
                    bool value => value,
                    HostingError => false,
                };
                if (!enabled)
                {
                    continue;
                }
            }

            result.Add(versionEntry.Entry);
        }

        return new AppRegistryList(projectId, tenant, result);
    }

    public static JsonElement ToHostResult(AppRegistryList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        var entries = new AppRegistryHostEntry[list.Apps.Count];
        for (var i = 0; i < list.Apps.Count; i++)
        {
            var app = list.Apps[i];
            entries[i] = new AppRegistryHostEntry(
                app.App,
                app.Mount,
                app.Version,
                app.Menu,
                app.Permissions,
                app.Tools,
                Untrusted: true);
        }

        var payload = new AppRegistryHostPayload(
            entries,
            Untrusted: true,
            DescribeManifestLimits.PermissionsNote,
            DescribeManifestLimits.TrustNote);
        return JsonSerializer.SerializeToElement(payload, HostingJson.Options);
    }

    public void InvalidateProject(string projectId)
    {
        if (string.IsNullOrEmpty(projectId))
        {
            return;
        }

        DropProject(projectId);
        Interlocked.Increment(ref _selectionEpoch);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _releaseSub.Dispose();
        _localSub.Dispose();
        _remoteSub.Dispose();
        _restoredSub.Dispose();
        _projects.Clear();
        _versions.Clear();
    }

    private async ValueTask<ProjectSnapshotResult> GetProjectSnapshotAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        var slot = _projects.GetOrAdd(projectId, static _ => new ProjectSlot());
        if (Volatile.Read(ref slot.Snapshot) is { } cached)
        {
            return cached;
        }

        var generation = Volatile.Read(ref slot.Generation);
        var listed = await _releases.ListAsync(projectId, cancellationToken).ConfigureAwait(false);
        var records = listed switch
        {
            AppReleaseAppRecords page => page,
            HostingError => null,
        };
        if (records is null)
        {
            return listed switch
            {
                HostingError error => error,
                AppReleaseAppRecords => HostingError.Storage(),
            };
        }

        var apps = new List<ProjectApp>(records.Items.Count);
        for (var i = 0; i < records.Items.Count; i++)
        {
            var record = records.Items[i];
            var active = record.Releases[0];
            VersionEntry? defaultEntry = null;
            if (!active.NeedsRedeploy && active.Manifest is not null)
            {
                var loaded = await GetOrLoadVersionEntryAsync(record.Key, active, cancellationToken).ConfigureAwait(false);
                if (loaded is VersionEntry entry)
                {
                    defaultEntry = entry;
                }
            }

            apps.Add(new ProjectApp(record.Key, defaultEntry));
        }

        var snapshot = new ProjectSnapshot([.. apps]);
        lock (slot.Gate)
        {
            if (slot.Generation == generation)
            {
                slot.Snapshot = snapshot;
            }
        }

        return snapshot;
    }

    private async ValueTask<VersionEntryResult> GetOrLoadVersionEntryAsync(
        AppKey key,
        AppReleaseRecord release,
        CancellationToken cancellationToken)
    {
        if (release.NeedsRedeploy || release.Manifest is not { } manifestJson)
        {
            return HostingError.Invalid("Release must be redeployed.");
        }

        var cacheKey = new VersionCacheKey(key.Id, release.Version);
        if (_versions.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var limits = await _resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        var manifestOutcome = AppManifestReader.Read(manifestJson, limits);
        var manifest = manifestOutcome switch
        {
            AppManifest parsed => parsed,
            HostingError => null,
        };
        if (manifest is null)
        {
            return manifestOutcome switch
            {
                HostingError error => error,
                AppManifest => HostingError.Invalid("Invalid app manifest."),
            };
        }

        var descOutcome = await _descriptions.GetAsync(key, release.Version, cancellationToken).ConfigureAwait(false);
        var described = descOutcome switch
        {
            StoredAppDescription stored => stored.Described,
            HostingError { Status: 404 } => AppDescribedManifest.Empty,
            HostingError => null,
        };
        if (described is null)
        {
            return descOutcome switch
            {
                HostingError error => error,
                StoredAppDescription => HostingError.Storage(),
            };
        }

        var mount = manifest.Routes.Count > 0
            ? DescribeManifestValidator.NormalizeMount(manifest.Routes[0].Path)
            : "/";
        var registryEntry = new AppRegistryEntry(
            key.Name,
            mount,
            release.Version,
            _origins.Url(key),
            described.Menu,
            described.Permissions,
            described.Tools,
            Untrusted: true);

        var tenancyRequired = manifest.Tenancy?.Required == true;
        var tenancyFeature = string.IsNullOrWhiteSpace(manifest.Tenancy?.Feature)
            ? null
            : manifest.Tenancy.Feature.Trim();

        var entry = new VersionEntry(release.Version, tenancyRequired, tenancyFeature, registryEntry);
        _versions.TryAdd(cacheKey, entry);
        return entry;
    }

    private async ValueTask<AppReleaseLookupResult> SelectReleaseAsync(
        AppKey key,
        string visitor,
        AppTenant? tenant,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _selectionEpoch);
        var cacheKey = new SelectionCacheKey(key.Id, tenantId ?? string.Empty, visitor);
        var now = _time.GetTimestamp();

        lock (_selectionLock)
        {
            SyncSelectionEpochLocked(epoch);
            if (_selections.TryGetValue(cacheKey, out var cached) && now < cached.Expires)
            {
                return cached.Entry;
            }
        }

        var outcome = await _selectRelease(key, null, visitor, tenant, cancellationToken).ConfigureAwait(false);
        if (outcome is AppReleaseLookupEntry entry)
        {
            var expires = now + (long)(SelectionTtl.TotalSeconds * _time.TimestampFrequency);
            lock (_selectionLock)
            {
                if (Volatile.Read(ref _selectionEpoch) == epoch)
                {
                    SyncSelectionEpochLocked(epoch);
                    if (_selections.Count >= MaxSelectionCacheEntries)
                    {
                        _selections.Clear();
                    }

                    _selections[cacheKey] = new SelectionCacheEntry(entry, expires);
                }
            }
        }

        return outcome;
    }

    private async ValueTask<FeatureEvalResult> EvaluateFeatureAsync(
        string projectId,
        string featureKey,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _featureEpoch);
        var cacheKey = new FeatureCacheKey(projectId, tenantId ?? string.Empty, featureKey);
        var now = _time.GetTimestamp();

        lock (_featureLock)
        {
            SyncFeatureEpochLocked(epoch);
            if (_featureCache.TryGetValue(cacheKey, out var cached) && now < cached.Expires)
            {
                return cached.Enabled;
            }
        }

        var outcome = await _features.EvaluateAsync(projectId, featureKey, tenantId, cancellationToken).ConfigureAwait(false);
        if (outcome is FeatureDecision decision)
        {
            var expires = now + (long)(FeatureTtl.TotalSeconds * _time.TimestampFrequency);
            lock (_featureLock)
            {
                if (Volatile.Read(ref _featureEpoch) == epoch)
                {
                    SyncFeatureEpochLocked(epoch);
                    if (_featureCache.Count >= MaxFeatureCacheEntries)
                    {
                        _featureCache.Clear();
                    }

                    _featureCache[cacheKey] = new FeatureCacheEntry(decision.Enabled, expires);
                }
            }

            return decision.Enabled;
        }

        return new HostingError(
            StatusCodes.Status503ServiceUnavailable,
            "unavailable",
            "Feature evaluation is temporarily unavailable.");
    }

    private void SyncSelectionEpochLocked(long epoch)
    {
        if (_cachedSelectionEpoch == epoch)
        {
            return;
        }

        _selections.Clear();
        _cachedSelectionEpoch = epoch;
    }

    private void SyncFeatureEpochLocked(long epoch)
    {
        if (_cachedFeatureEpoch == epoch)
        {
            return;
        }

        _featureCache.Clear();
        _cachedFeatureEpoch = epoch;
    }

    private void OnReleaseChanged(AppReleaseChanged change)
    {
        DropProject(change.Key.ProjectId);
        DropVersionsForApp(change.Key.Id);
        Interlocked.Increment(ref _selectionEpoch);
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        var isHostingDb = string.Equals(batch.DatabaseKey, _hostingDatabaseKey, StringComparison.Ordinal);
        var isSystemDb = string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal);
        if (!isHostingDb && !isSystemDb)
        {
            return;
        }

        var dropApps = false;
        var dropFeatures = false;
        var dropSelections = false;

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var collection = batch.Entries[i].Collection;
            if (string.Equals(collection, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal))
            {
                if (isHostingDb)
                {
                    dropApps = true;
                    dropSelections = true;
                }

                if (isSystemDb)
                {
                    dropFeatures = true;
                    dropSelections = true;
                }

                break;
            }

            if (isHostingDb && (string.Equals(collection, HostingSchema.Apps, StringComparison.Ordinal)
                || string.Equals(collection, DescribeManifestStore.Collection, StringComparison.Ordinal)))
            {
                dropApps = true;
                dropSelections = true;
            }

            if (isSystemDb && string.Equals(collection, FeatureGateStore.Collection, StringComparison.Ordinal))
            {
                dropFeatures = true;
            }
        }

        if (dropApps)
        {
            DropAllProjects();
            _versions.Clear();
        }

        if (dropSelections)
        {
            Interlocked.Increment(ref _selectionEpoch);
        }

        if (dropFeatures)
        {
            Interlocked.Increment(ref _featureEpoch);
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _hostingDatabaseKey, StringComparison.Ordinal))
        {
            DropAllProjects();
            _versions.Clear();
            Interlocked.Increment(ref _selectionEpoch);
        }

        if (string.Equals(restored.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _featureEpoch);
            Interlocked.Increment(ref _selectionEpoch);
        }
    }

    private void DropProject(string projectId)
    {
        if (_projects.TryGetValue(projectId, out var slot))
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Snapshot = null;
            }
        }
    }

    private void DropAllProjects()
    {
        foreach (var slot in _projects.Values)
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Snapshot = null;
            }
        }
    }

    private void DropVersionsForApp(string appId)
    {
        foreach (var key in _versions.Keys)
        {
            if (string.Equals(key.AppId, appId, StringComparison.Ordinal))
            {
                _versions.TryRemove(key, out _);
            }
        }
    }

    private readonly record struct VersionCacheKey(string AppId, string Version);
    private readonly record struct SelectionCacheKey(string AppId, string TenantId, string Visitor);
    private readonly record struct FeatureCacheKey(string ProjectId, string TenantId, string FeatureKey);
    private readonly record struct SelectionCacheEntry(AppReleaseLookupEntry Entry, long Expires);
    private readonly record struct FeatureCacheEntry(bool Enabled, long Expires);

    private sealed record VersionEntry(
        string Version,
        bool TenancyRequired,
        string? TenancyFeature,
        AppRegistryEntry Entry);

    private sealed record ProjectApp(AppKey Key, VersionEntry? DefaultEntry);
    private sealed record ProjectSnapshot(ProjectApp[] Apps);

    private readonly union ProjectSnapshotResult(ProjectSnapshot, HostingError);
    private readonly union VersionEntryResult(VersionEntry, HostingError);
    private readonly union FeatureEvalResult(bool, HostingError);

    private sealed class ProjectSlot
    {
        public readonly Lock Gate = new();
        public long Generation;
        public ProjectSnapshot? Snapshot;
    }
}

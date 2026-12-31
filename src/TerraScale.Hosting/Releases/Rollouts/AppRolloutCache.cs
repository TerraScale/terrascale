using System.Collections.Concurrent;
using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Hosting;

public sealed class AppRolloutCache : IDisposable
{
    private readonly AppRolloutStore _store;
    private readonly string _databaseKey;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private readonly ConcurrentDictionary<string, CacheSlot> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectAppsSlot> _projectApps = new(StringComparer.Ordinal);
    private readonly Lock _lookupGate = new();
    private long _lookupWindow;
    private int _lookupCount;
    private int _disposed;

    public AppRolloutCache(AppRolloutStore store, DocumentEngine engine, HostingDatabase database)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        _store = store;
        _databaseKey = database.DatabaseKey;
        _local = engine.AddLocalCommitListener(OnCommitted);
        _remote = engine.AddRemoteApplyListener(OnCommitted);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public async ValueTask<AppRolloutRecordResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var loaded = await GetPreparedAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            PreparedApp prepared => prepared.Record,
            HostingError error => error,
        };
    }

    public ValueTask<AppReleaseLookupResult> SelectAsync(
        AppKey key,
        string? previewVersion,
        string visitor,
        TimeProvider time,
        CancellationToken cancellationToken) =>
        SelectAsync(key, previewVersion, visitor, tenant: null, time, cancellationToken);

    public async ValueTask<AppReleaseLookupResult> SelectAsync(
        AppKey key,
        string? previewVersion,
        string visitor,
        AppTenant? tenant,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(time);

        var loaded = await GetPreparedAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            PreparedApp prepared => ResolveFromPrepared(prepared, previewVersion, visitor, tenant, time.GetUtcNow()),
            HostingError error => error,
        };
    }

    public void Publish(AppRolloutRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var prepared = BuildPrepared(record);
        var slot = _entries.GetOrAdd(record.Key.Id, static _ => new CacheSlot());
        lock (slot.Gate)
        {
            slot.Generation++;
            slot.Value = prepared;
        }
    }

    public async ValueTask<bool> HasAppAsync(string projectId, string app, CancellationToken ct) =>
        await GetProjectAppNamesAsync(projectId, ct) is { } names && Array.IndexOf(names, app) >= 0;

    public async ValueTask<AppKey?> ResolveHashedAppAsync(
        string projectId,
        string namePrefix,
        string nameHash,
        CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidProjectId(projectId))
        {
            return null;
        }

        var names = await GetProjectAppNamesAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (names is null)
        {
            return null;
        }

        AppKey? match = null;
        for (var i = 0; i < names.Length; i++)
        {
            if (AppPreviewAddress.MatchesHashedName(names[i], namePrefix, nameHash))
            {
                if (match is not null)
                {
                    return null;
                }

                match = new AppKey(projectId, names[i]);
            }
        }

        return match;
    }

    public void Invalidate(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        DropEntry(key.Id);
        DropProject(key.ProjectId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
        _entries.Clear();
        _projectApps.Clear();
    }

    private async ValueTask<PreparedResult> GetPreparedAsync(AppKey key, CancellationToken cancellationToken)
    {
        var slot = _entries.GetOrAdd(key.Id, static _ => new CacheSlot());
        if (Volatile.Read(ref slot.Value) is { } cached)
        {
            return cached;
        }

        var generation = Volatile.Read(ref slot.Generation);
        var loaded = await _store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            AppRolloutRecord record => StoreAndReturn(slot, generation, BuildPrepared(record)),
            HostingError error => error,
        };
    }

    private async ValueTask<string[]?> GetProjectAppNamesAsync(string projectId, CancellationToken cancellationToken)
    {
        if (_projectApps.TryGetValue(projectId, out var slot) && Volatile.Read(ref slot.Names) is { } cached)
        {
            return cached;
        }

        lock (_lookupGate)
        {
            var now = TimeProvider.System.GetTimestamp();
            if (TimeProvider.System.GetElapsedTime(_lookupWindow, now) >= TimeSpan.FromSeconds(1))
            {
                _lookupWindow = now;
                _lookupCount = 0;
            }
            if (++_lookupCount > 32)
            {
                return null;
            }
            if (_projectApps.Count >= 4096)
            {
                _projectApps.Clear();
            }
            slot = _projectApps.GetOrAdd(projectId, static _ => new ProjectAppsSlot());
        }
        var generation = Volatile.Read(ref slot.Generation);
        var listed = await _store.ListAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (listed is not IReadOnlyList<AppRolloutRecord> records)
        {
            return null;
        }

        var names = new string[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            names[i] = records[i].Key.Name;
        }

        lock (slot.Gate)
        {
            if (slot.Generation == generation)
            {
                slot.Names = names;
            }
        }

        return names;
    }

    private static AppReleaseLookupResult ResolveFromPrepared(
        PreparedApp prepared,
        string? previewVersion,
        string visitor,
        AppTenant? tenant,
        DateTimeOffset now)
    {
        if (!string.IsNullOrEmpty(previewVersion))
        {
            if (!AppPreviewAddress.IsSelector(previewVersion) && !AppPreviewAddress.IsValidShortOrFullVersion(previewVersion))
            {
                return HostingError.Missing();
            }

            PreparedPreview? matched = null;
            for (var i = 0; i < prepared.Previews.Length; i++)
            {
                var item = prepared.Previews[i];
                if (item.Version != previewVersion && !AppPreviewAddress.MatchesVersion(item.Version, previewVersion))
                {
                    continue;
                }

                if (matched is not null)
                {
                    return HostingError.Missing();
                }

                matched = item;
            }

            if (matched is null || matched.ExpiresAt <= now)
            {
                return HostingError.Missing();
            }

            return matched.Entry;
        }

        if (tenant is not null
            && prepared.TenantPinEntries is { } pinEntries
            && pinEntries.TryGetValue(tenant.Id, out var pinnedEntry))
        {
            return pinnedEntry;
        }

        if (prepared.ActiveRollout is { } rollout
            && prepared.CandidateEntry is { } candidate
            && AppRolloutBucketing.IsInCandidate(prepared.Record.Key, rollout.Salt, visitor, rollout.Percentage))
        {
            return candidate;
        }

        return prepared.BaselineEntry;
    }

    private static PreparedApp BuildPrepared(AppRolloutRecord record)
    {
        var baseline = new AppReleaseLookupEntry(record.Key, record.Releases[0], record.UpdatedAt);
        AppRolloutState? activeRollout = null;
        AppReleaseLookupEntry? candidate = null;
        if (record.Rollout is { } rollout
            && string.Equals(rollout.BaselineVersion, record.Version, StringComparison.Ordinal)
            && rollout.Percentage > 0)
        {
            activeRollout = rollout;
            candidate = new AppReleaseLookupEntry(record.Key, rollout.Candidate, record.UpdatedAt);
        }

        var previews = record.Previews.Count == 0
            ? []
            : new PreparedPreview[record.Previews.Count];
        for (var i = 0; i < record.Previews.Count; i++)
        {
            var preview = record.Previews[i];
            var effectiveRelease = BuildEffectivePreviewRelease(preview);
            var scope = new AppPreviewScope($"{preview.Key ?? preview.Version}/{preview.CreatedAt.UtcTicks}", preview.Secrets);
            var entry = new AppReleaseLookupEntry(record.Key with { Preview = scope }, effectiveRelease, record.UpdatedAt);
            previews[i] = new PreparedPreview(preview.Key is null ? preview.Version : AppPreviewAddress.Selector(preview.Key), preview.ExpiresAt, entry);
        }

        FrozenDictionary<string, AppReleaseLookupEntry>? tenantPinEntries = null;
        if (record.TenantPins is { Pins.Count: > 0 } tenantPins)
        {
            var entryByVersion = new Dictionary<string, AppReleaseLookupEntry>(tenantPins.Releases.Count, StringComparer.Ordinal);
            foreach (var (ver, rel) in tenantPins.Releases)
            {
                entryByVersion[ver] = new AppReleaseLookupEntry(record.Key, rel, record.UpdatedAt);
            }

            var pinMap = new Dictionary<string, AppReleaseLookupEntry>(tenantPins.Pins.Count, StringComparer.Ordinal);
            foreach (var (tenantId, pin) in tenantPins.Pins)
            {
                if (entryByVersion.TryGetValue(pin.Version, out var entry))
                {
                    pinMap[tenantId] = entry;
                }
            }

            if (pinMap.Count > 0)
            {
                tenantPinEntries = pinMap.ToFrozenDictionary(StringComparer.Ordinal);
            }
        }

        return new PreparedApp(record, baseline, activeRollout, candidate, previews, tenantPinEntries);
    }

    private static AppReleaseRecord BuildEffectivePreviewRelease(AppPreviewRecord preview)
    {
        if (preview.Release.Manifest is not { } rawManifest)
        {
            return preview.Release;
        }

        var built = AppPreviewManifest.BuildEffectiveManifest(
            rawManifest,
            preview.DatabaseOverrides,
            preview.BucketOverrides);
        return built switch
        {
            System.Text.Json.JsonElement effective => preview.Release with { Manifest = effective },
            HostingError => preview.Release,
        };
    }

    private static PreparedApp StoreAndReturn(CacheSlot slot, long observedGeneration, PreparedApp prepared)
    {
        lock (slot.Gate)
        {
            if (slot.Generation == observedGeneration)
            {
                slot.Value = prepared;
            }
        }

        return prepared;
    }

    private void DropEntry(string appId)
    {
        if (_entries.TryGetValue(appId, out var slot))
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Value = null;
            }
        }
    }

    private void DropProject(string projectId)
    {
        if (_projectApps.TryGetValue(projectId, out var slot))
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Names = null;
            }
        }
    }

    private void DropAll()
    {
        foreach (var slot in _entries.Values)
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Value = null;
            }
        }

        foreach (var slot in _projectApps.Values)
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Names = null;
            }
        }
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal))
            {
                DropAll();
                continue;
            }

            if (!string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.DocId))
            {
                DropAll();
                continue;
            }

            DropEntry(entry.DocId);
            var sep = entry.DocId.IndexOf('_');
            if (sep > 0)
            {
                DropProject(entry.DocId[..sep]);
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            DropAll();
        }
    }

    private readonly union PreparedResult(PreparedApp, HostingError);

    private sealed record PreparedPreview(string Version, DateTimeOffset ExpiresAt, AppReleaseLookupEntry Entry);

    private sealed record PreparedApp(
        AppRolloutRecord Record,
        AppReleaseLookupEntry BaselineEntry,
        AppRolloutState? ActiveRollout,
        AppReleaseLookupEntry? CandidateEntry,
        PreparedPreview[] Previews,
        FrozenDictionary<string, AppReleaseLookupEntry>? TenantPinEntries);

    private sealed class CacheSlot
    {
        public readonly Lock Gate = new();
        public long Generation;
        public PreparedApp? Value;
    }

    private sealed class ProjectAppsSlot
    {
        public readonly Lock Gate = new();
        public long Generation;
        public string[]? Names;
    }
}

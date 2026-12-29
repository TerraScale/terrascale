using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge.Assets;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed record SharedAssetReadyVersion(
    SharedAssetVersionRecord Record,
    AppAssetIndex Index)
{
    public string Version => Record.Version;
    public string ShortVersion => Record.ShortVersion;
}

internal sealed class SharedAssetCache : IHostedService, IDisposable
{
    private static readonly int[] RetryDelaysMs = [25, 50, 100, 200, 400, 800, 1500, 3000];

    private readonly SharedAssetStore _store;
    private readonly SharedAssetBlobsAdapter _adapter;
    private readonly AppAssetCompressionCache _compression;
    private readonly AppAssetVerifier _verifier;
    private readonly string _databaseKey;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private readonly ConcurrentDictionary<string, BundleSlot> _bundles = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    public SharedAssetCache(
        SharedAssetStore store,
        SharedAssetBlobs blobs,
        DocumentEngine engine,
        HostingDatabase database,
        AppAssetOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);

        _store = store;
        _adapter = new SharedAssetBlobsAdapter(blobs);
        var assetOptions = options ?? new AppAssetOptions();
        _compression = new AppAssetCompressionCache(assetOptions);
        _verifier = new AppAssetVerifier(_adapter, assetOptions, _compression.DirectoryPath);
        _databaseKey = database.DatabaseKey;
        _local = engine.AddLocalCommitListener(OnCommitted);
        _remote = engine.AddRemoteApplyListener(OnCommitted);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    internal SharedAssetBlobsAdapter Adapter => _adapter;
    internal AppAssetCompressionCache Compression => _compression;
    internal AppAssetVerifier Verifier => _verifier;

    public bool TryGetCurrent(SharedAssetBundleKey key, out SharedAssetReadyVersion? current)
    {
        if (_bundles.TryGetValue(key.Id, out var slot))
        {
            var snap = Volatile.Read(ref slot.Snapshot);
            if (snap?.Current is { } active)
            {
                current = active;
                return true;
            }
        }

        current = null;
        return false;
    }

    public bool TryGetByShortVersion(SharedAssetBundleKey key, string shortVersion, out SharedAssetReadyVersion? version)
    {
        if (_bundles.TryGetValue(key.Id, out var slot))
        {
            var snap = Volatile.Read(ref slot.Snapshot);
            if (snap is not null && snap.ByShort.TryGetValue(shortVersion, out var found))
            {
                version = found;
                return true;
            }
        }

        version = null;
        return false;
    }

    public async ValueTask<bool> EnsureVersionReadyAsync(
        SharedAssetBundleKey key,
        SharedAssetVersionRecord version,
        CancellationToken cancellationToken)
    {
        var index = await VerifyVersionAsync(key, version, cancellationToken).ConfigureAwait(false);
        if (index is null)
        {
            return false;
        }

        RecordReady(key, new SharedAssetReadyVersion(version, index), promoteIfTarget: false);
        return true;
    }

    public void PublishReady(
        SharedAssetBundleKey key,
        SharedAssetBundleRecord record,
        SharedAssetVersionRecord activeVersion,
        AppAssetIndex activeIndex)
    {
        var slot = _bundles.GetOrAdd(key.Id, static _ => new BundleSlot());
        var allowedShorts = AllowedShorts(record.Versions);
        lock (slot.Gate)
        {
            var next = new Dictionary<string, SharedAssetReadyVersion>(StringComparer.Ordinal);
            if (slot.Snapshot is { } prev)
            {
                foreach (var pair in prev.ByShort)
                {
                    if (allowedShorts.Contains(pair.Key))
                    {
                        next[pair.Key] = pair.Value;
                    }
                }
            }

            var ready = new SharedAssetReadyVersion(activeVersion, activeIndex);
            next[ready.ShortVersion] = ready;
            slot.TargetVersion = activeVersion.Version;
            slot.UpdatedAt = record.UpdatedAt;
            slot.Snapshot = new BundleSnapshot(ready, next);
            slot.Generation++;
        }

        if (record.Versions.Count > 1)
        {
            ScheduleWarmup(key);
        }
    }

    public void Remove(SharedAssetBundleKey key)
    {
        if (_bundles.TryRemove(key.Id, out var slot))
        {
            slot.CancelWarmup();
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.TargetVersion = null;
                slot.Snapshot = null;
            }
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReloadAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdown.Cancel();
        return Task.CompletedTask;
    }

    public async ValueTask ReloadAllAsync(CancellationToken cancellationToken)
    {
        try
        {
            var all = await _store.ListAllAsync(cancellationToken).ConfigureAwait(false);
            if (all is not SharedAssetBundleRecords records)
            {
                return;
            }

            for (var i = 0; i < records.Items.Count; i++)
            {
                var record = records.Items[i];
                ScheduleWarmup(record.Key, record);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
        foreach (var slot in _bundles.Values)
        {
            slot.CancelWarmup();
        }

        _bundles.Clear();
        _compression.Dispose();
        _shutdown.Dispose();
    }

    internal async ValueTask<AppAssetIndex?> VerifyVersionAsync(
        SharedAssetBundleKey key,
        SharedAssetVersionRecord version,
        CancellationToken cancellationToken)
    {
        var adapterKey = new AppKey(key.ProjectId, key.Name);
        var entries = await ReadIndexEntriesAsync(adapterKey, version.AssetIndexSha256, cancellationToken).ConfigureAwait(false);
        if (entries is null)
        {
            return null;
        }

        var index = new AppAssetIndex(entries);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            using var verified = await _verifier.EnsureVerifiedAsync(adapterKey, entry, needPayload: false, cancellationToken).ConfigureAwait(false);
            switch (verified.Status)
            {
                case AppAssetVerifyStatus.AlreadyVerified:
                case AppAssetVerifyStatus.VerifiedBuffered:
                case AppAssetVerifyStatus.VerifiedSpool:
                case AppAssetVerifyStatus.VerifiedStreamOnly:
                    break;
                case AppAssetVerifyStatus.DigestMismatch:
                case AppAssetVerifyStatus.StorageError:
                    return null;
            }
        }

        return index;
    }

    private async ValueTask<IReadOnlyList<AppAssetEntry>?> ReadIndexEntriesAsync(
        AppKey adapterKey,
        string assetIndexSha256,
        CancellationToken cancellationToken)
    {
        var opened = await _adapter.OpenAsync(adapterKey, assetIndexSha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is not AppBlobContent content)
        {
            return null;
        }

        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes is < 0 or > AppReleaseLimits.MaxAssetIndexBytes)
            {
                return null;
            }

            var capacity = content.Bytes > 0 ? (int)Math.Min(content.Bytes, AppReleaseLimits.MaxAssetIndexBytes) : 256;
            using var buffer = new MemoryStream(capacity);
            await using var bounded = new BoundedReadStream(content.Content, AppReleaseLimits.MaxAssetIndexBytes, leaveOpen: true);
            await bounded.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bounded.Exceeded)
            {
                return null;
            }

            var span = buffer.TryGetBuffer(out var seg) ? seg.AsSpan() : buffer.ToArray().AsSpan();
            return AppReleaseDigest.DeserializeAssetIndex(span, assetIndexSha256) switch
            {
                IReadOnlyList<AppAssetEntry> list => list,
                HostingError => null,
            };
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
                _ = Task.Run(() => ReloadAllAsync(_shutdown.Token));
                continue;
            }

            if (!string.Equals(entry.Collection, SharedAssetStore.Collection, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.DocId))
            {
                _ = Task.Run(() => ReloadAllAsync(_shutdown.Token));
                continue;
            }

            if (TryParseBundleKey(entry.DocId) is not { } key)
            {
                continue;
            }

            if (entry.Kind == OpLogKinds.DocumentDelete)
            {
                Remove(key);
                continue;
            }

            ScheduleWarmup(key);
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            foreach (var slot in _bundles.Values)
            {
                slot.CancelWarmup();
            }

            _bundles.Clear();
            _ = Task.Run(() => ReloadAllAsync(_shutdown.Token));
        }
    }

    private void ScheduleWarmup(SharedAssetBundleKey key, SharedAssetBundleRecord? knownRecord = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var slot = _bundles.GetOrAdd(key.Id, static _ => new BundleSlot());
        CancellationToken token;
        long generation;
        lock (slot.Gate)
        {
            slot.Generation++;
            generation = slot.Generation;
            slot.ReplaceWarmupCts(_shutdown.Token, out token);
        }

        _ = Task.Run(() => WarmBundleAsync(key, slot, generation, knownRecord, token), token);
    }

    private async Task WarmBundleAsync(
        SharedAssetBundleKey key,
        BundleSlot slot,
        long generation,
        SharedAssetBundleRecord? initialRecord,
        CancellationToken cancellationToken)
    {
        try
        {
            SharedAssetBundleRecord record;
            if (initialRecord is not null)
            {
                record = initialRecord;
            }
            else
            {
                var loaded = await _store.GetAsync(key, cancellationToken).ConfigureAwait(false);
                var found = loaded switch
                {
                    SharedAssetBundleRecord ok => ok,
                    HostingError { Status: 404 } => null,
                    HostingError => null,
                };
                if (found is null)
                {
                    if (loaded is HostingError { Status: 404 })
                    {
                        Remove(key);
                    }

                    return;
                }

                record = found;
            }

            ApplyPruneAndFastPromote(slot, generation, record);

            var attempt = 0;
            while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                if (!IsCurrentGeneration(slot, generation))
                {
                    return;
                }

                var pending = GetPendingVersions(slot, record.Versions);
                if (pending.Count == 0)
                {
                    return;
                }

                var allReady = true;
                for (var i = 0; i < pending.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested || !IsCurrentGeneration(slot, generation))
                    {
                        return;
                    }

                    var target = pending[i];
                    var index = await VerifyVersionAsync(key, target, cancellationToken).ConfigureAwait(false);
                    if (index is null)
                    {
                        allReady = false;
                        continue;
                    }

                    RecordReady(key, new SharedAssetReadyVersion(target, index), promoteIfTarget: true, expectedGeneration: generation, targetVersion: record.Version);
                }

                if (allReady)
                {
                    return;
                }

                var delay = RetryDelaysMs[Math.Min(attempt, RetryDelaysMs.Length - 1)];
                attempt++;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void ApplyPruneAndFastPromote(BundleSlot slot, long generation, SharedAssetBundleRecord record)
    {
        var allowed = AllowedShorts(record.Versions);
        lock (slot.Gate)
        {
            if (slot.Generation != generation)
            {
                return;
            }

            slot.TargetVersion = record.Version;
            slot.UpdatedAt = record.UpdatedAt;
            var prev = slot.Snapshot;
            if (prev is null)
            {
                return;
            }

            var next = new Dictionary<string, SharedAssetReadyVersion>(StringComparer.Ordinal);
            foreach (var pair in prev.ByShort)
            {
                if (allowed.Contains(pair.Key))
                {
                    next[pair.Key] = pair.Value;
                }
            }

            var targetShort = SharedAssetDigest.ShortVersion(record.Version);
            SharedAssetReadyVersion? current;
            if (next.TryGetValue(targetShort, out var readyTarget))
            {
                current = readyTarget;
            }
            else if (prev.Current is { } previousCurrent && next.ContainsKey(previousCurrent.ShortVersion))
            {
                current = previousCurrent;
            }
            else
            {
                current = null;
            }

            slot.Snapshot = new BundleSnapshot(current, next);
        }
    }

    private void RecordReady(
        SharedAssetBundleKey key,
        SharedAssetReadyVersion ready,
        bool promoteIfTarget,
        long? expectedGeneration = null,
        string? targetVersion = null)
    {
        var slot = _bundles.GetOrAdd(key.Id, static _ => new BundleSlot());
        lock (slot.Gate)
        {
            if (expectedGeneration is { } gen && slot.Generation != gen)
            {
                return;
            }

            var prev = slot.Snapshot;
            var next = prev is null
                ? new Dictionary<string, SharedAssetReadyVersion>(StringComparer.Ordinal)
                : new Dictionary<string, SharedAssetReadyVersion>(prev.ByShort, StringComparer.Ordinal);
            next[ready.ShortVersion] = ready;

            var activeTarget = targetVersion ?? slot.TargetVersion;
            var current = prev?.Current;
            if (promoteIfTarget && string.Equals(ready.Version, activeTarget, StringComparison.Ordinal))
            {
                current = ready;
            }

            slot.Snapshot = new BundleSnapshot(current, next);
        }
    }

    private static List<SharedAssetVersionRecord> GetPendingVersions(BundleSlot slot, IReadOnlyList<SharedAssetVersionRecord> versions)
    {
        var snap = Volatile.Read(ref slot.Snapshot);
        var pending = new List<SharedAssetVersionRecord>(versions.Count);
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            if (snap is null || !snap.ByShort.TryGetValue(v.ShortVersion, out var ready) || !string.Equals(ready.Version, v.Version, StringComparison.Ordinal))
            {
                pending.Add(v);
            }
        }

        return pending;
    }

    private static bool IsCurrentGeneration(BundleSlot slot, long generation)
    {
        lock (slot.Gate)
        {
            return slot.Generation == generation;
        }
    }

    private static HashSet<string> AllowedShorts(IReadOnlyList<SharedAssetVersionRecord> versions)
    {
        var allowed = new HashSet<string>(versions.Count, StringComparer.Ordinal);
        for (var i = 0; i < versions.Count; i++)
        {
            allowed.Add(versions[i].ShortVersion);
        }

        return allowed;
    }

    private static SharedAssetBundleKey? TryParseBundleKey(string docId)
    {
        var separator = docId.IndexOf('_');
        if (separator <= 0 || separator >= docId.Length - 1)
        {
            return null;
        }

        var projectId = docId[..separator];
        var name = docId[(separator + 1)..];
        return AppOrigins.IsValidProjectId(projectId) && AppOrigins.IsValidName(name)
            ? new SharedAssetBundleKey(projectId, name)
            : null;
    }

    private sealed record BundleSnapshot(
        SharedAssetReadyVersion? Current,
        Dictionary<string, SharedAssetReadyVersion> ByShort);

    private sealed class BundleSlot
    {
        public readonly Lock Gate = new();
        public long Generation;
        public string? TargetVersion;
        public DateTimeOffset UpdatedAt;
        public BundleSnapshot? Snapshot;
        private CancellationTokenSource? _warmupCts;

        public void ReplaceWarmupCts(CancellationToken shutdown, out CancellationToken token)
        {
            _warmupCts?.Cancel();
            _warmupCts?.Dispose();
            _warmupCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            token = _warmupCts.Token;
        }

        public void CancelWarmup()
        {
            lock (Gate)
            {
                _warmupCts?.Cancel();
                _warmupCts?.Dispose();
                _warmupCts = null;
            }
        }
    }
}

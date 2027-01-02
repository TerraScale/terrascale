using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.StorageMigration;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredStorageService : IDisposable, IServerInitializer
{
    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            TierStateSaved => new StartupReady(),
            TierStorageFailure failure => new StartupFailed("Tiered storage", failure.Message),
        };
    public const string SnapshotContentType = "application/zstd";

    public const string ManifestContentType = "application/json";

    public const long MaxManifestBytes = 64 * 1024;

    private readonly KeyedGatePool _snapshotGates = new();
    private readonly TieredStorageConfig _config;
    private readonly ServerConfig _serverConfig;
    private readonly ObjectStoreClient _s3;
    private readonly SnapshotStreamCodec _codec;
    private readonly DocumentEngine _engine;
    private readonly TieredStorageStore _store;
    private readonly PrefixPurgeStore _purges;
    private readonly BackupStore _backups;
    private readonly PlatformEventBus _bus;
    private readonly LiveDatabasePin _livePins;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TieredStorageService> _logger;
    private readonly StorageMigrationWorker? _storageMigration;
    private Action<string>? _evictedListener;
    private Func<string, CancellationToken, ValueTask<PeerConfirmationOutcome>>? _peerCatchUpChecker;

    public TieredStorageService(
        TieredStorageConfig config, ServerConfig serverConfig, ObjectStoreClient s3, SnapshotStreamCodec codec,
        DocumentEngine engine, TieredStorageStore store, PrefixPurgeStore purges, BackupStore backups,
        PlatformEventBus bus, LiveDatabasePin livePins, TimeProvider timeProvider, ILogger<TieredStorageService> logger,
        StorageMigrationWorker? storageMigration = null)
    {
        ArgumentNullException.ThrowIfNull(livePins);
        _config = config; _serverConfig = serverConfig; _metadata = new SnapshotMetadataCache(serverConfig.DataDirectory);
        _s3 = s3; _codec = codec; _engine = engine; _store = store; _purges = purges; _backups = backups;
        _bus = bus; _livePins = livePins; _timeProvider = timeProvider; _logger = logger; _storageMigration = storageMigration;
    }

    public TieredStorageConfig Config => _config;

    public bool IsEnabled => _config.Enabled && _s3.IsEnabled;

    public bool LocalWritesSealed => _engine.LocalWritesSealed;

    public string NodeId => _engine.NodeId;

    public static string LegacySnapshotKey(string databaseKey) => $"dbs/{databaseKey}/latest.sqlite.zst";

    public static string LegacyManifestKey(string databaseKey) => $"dbs/{databaseKey}/manifest.json";

    public static string NodePrefix(string nodeId, string databaseKey) => $"dbs/{nodeId}/{databaseKey}/";

    public static string ManifestKey(string nodeId, string databaseKey) => $"{NodePrefix(nodeId, databaseKey)}manifest.json";

    public static string SnapshotKey(string nodeId, string databaseKey, long restoreEpoch, long maxHlc, Ulid id) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{NodePrefix(nodeId, databaseKey)}snapshots/{restoreEpoch}-{maxHlc}-{id}.sqlite.zst");

    public string ManifestKey(string databaseKey) => ManifestKey(NodeId, databaseKey);

    public void SetPeerCatchUpChecker(Func<string, CancellationToken, ValueTask<PeerConfirmationOutcome>>? checker) => Volatile.Write(ref _peerCatchUpChecker, checker);

    public ValueTask<TierColdLookupOutcome> GetLocalColdAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.GetLocalColdAsync(databaseKey, cancellationToken);

    public ValueTask<TierStateListOutcome> ListLocalColdPageAsync(string? afterDatabaseKey, int limit, CancellationToken cancellationToken) =>
        _store.ListLocalColdPageAsync(afterDatabaseKey, limit, cancellationToken);

    public ValueTask<TierStateLookupOutcome> GetStateAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.GetAsync(databaseKey, cancellationToken);

    public void InvalidateState(string databaseKey) => _store.Invalidate(databaseKey);

    public void SetEvictedListener(Action<string>? listener) => Volatile.Write(ref _evictedListener, listener);

    public string LocalDatabasePath(string databaseKey) => _engine.ResolveDatabasePath(databaseKey);

    public async ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken)
    {
        using var lease = await _snapshotGates.AcquireAsync(databaseKey, cancellationToken);
        return _engine.DatabaseExists(databaseKey)
            ? await _store.MarkHotAsync(databaseKey, cancellationToken)
            : new TierStateSaved(databaseKey);
    }

    public async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var epochs = await _backups.InitializeAsync(cancellationToken);
        var epochFailure = epochs switch
        {
            BackupStoreReady => (TierStorageFailure?)null,
            BackupStorageFailure failure => new TierStorageFailure(failure.Message),
        };
        if (epochFailure is { } failed)
        {
            return failed;
        }

        var queue = await _purges.InitializeAsync(cancellationToken);
        if (queue is TierStorageFailure queueFailure)
        {
            return queueFailure;
        }

        var initialized = await _store.InitializeAsync(cancellationToken);
        var ready = initialized switch
        {
            TierStateSaved => true,
            TierStorageFailure => false,
        };
        if (ready)
        {
            _engine.SweepTieringTempFiles();
            SubscribeToPlatformEvents();
            LogInitialized(_logger, IsEnabled, TieredStorageStore.CacheCapacity);
        }

        return initialized;
    }

    private readonly record struct ColdReuseSkipped(ReadManifestOutcome? Manifest = null);

    private readonly union ColdReuseCheckOutcome(EvictDatabaseResponse, ColdReuseSkipped, TierEvictConflict, TierStorageFailure);

    private async ValueTask<ColdReuseCheckOutcome> TryReuseColdSnapshotAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled || ValidateDatabaseKey(databaseKey) is not null)
        {
            return new ColdReuseSkipped();
        }

        var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
        switch (epoch)
        {
            case long current when restoreEpoch < current:
                return new TierEvictConflict(databaseKey, "This node has not adopted the latest restore yet. Retry eviction after replication catches up.");
            case long:
                break;
            case TierStorageFailure failure:
                return failure;
        }

        var tombstone = await _engine.GetDatabaseTombstoneAsync(databaseKey, cancellationToken);
        switch (tombstone)
        {
            case DatabaseTombstone deleted when deleted.Hlc >= maxHlc:
                return new TierEvictConflict(databaseKey, "The snapshot does not contain changes newer than the database deletion.");
            case DatabaseTombstone:
            case DatabaseTombstoneMissing:
                break;
            case StorageFailure failure:
                return new TierStorageFailure($"Reading the database tombstone failed: {failure.Detail}");
        }

        var existingState = await _store.GetAsync(databaseKey, cancellationToken);
        if (existingState is not DatabaseStorageState { Legacy: false } state
            || !string.Equals(state.NodeId, NodeId, StringComparison.Ordinal)
            || state.S3Key is not { Length: > 0 } snapshotKey
            || !snapshotKey.StartsWith($"{NodePrefix(NodeId, databaseKey)}snapshots/", StringComparison.Ordinal)
            || state.RawSha256 is not { Length: 64 } rawSha
            || state.RawBytes <= 0
            || state.CompressedBytes <= 0
            || state.RestoreEpoch != restoreEpoch
            || state.LastSeq != lastSeq
            || state.MaxHlc != maxHlc)
        {
            return new ColdReuseSkipped();
        }

        var manifestRead = await ReadManifestAsync(ManifestKey(databaseKey), databaseKey, cancellationToken);
        ReadManifestOutcome? cachedManifest = manifestRead is ManifestReadFailed ? null : manifestRead;
        if (manifestRead is not TieredManifest manifest
            || (_config.DocumentIndexEnabled && manifest.Ranges is null)
            || !string.Equals(manifest.SnapshotKey, snapshotKey, StringComparison.Ordinal)
            || !string.Equals(manifest.RawSha256, rawSha, StringComparison.OrdinalIgnoreCase)
            || manifest.RawBytes != state.RawBytes
            || manifest.CompressedBytes != state.CompressedBytes
            || manifest.RestoreEpoch != restoreEpoch
            || manifest.LastSeq != lastSeq
            || manifest.Hlc != maxHlc)
        {
            return new ColdReuseSkipped(cachedManifest);
        }

        var headOutcome = await _s3.HeadAsync(snapshotKey, cancellationToken);
        var objectPresent = headOutcome switch
        {
            ObjectHead head => head.SizeBytes == manifest.CompressedBytes,
            ObjectNotFound => false,
            StorageError => false,
        };
        if (!objectPresent)
        {
            return new ColdReuseSkipped(cachedManifest);
        }

        var evictedAt = _timeProvider.GetUtcNow();
        var updatedState = state with
        {
            ProjectId = projectId,
            DatabaseName = databaseName,
            Tier = StorageTier.Cold,
            LastEvictedAt = evictedAt,
            LastEvictedNode = NodeId,
            NodeId = NodeId,
            ManifestKey = ManifestKey(databaseKey),
        };
        var saved = await _store.SaveAsync(updatedState, cancellationToken);
        if (saved is TierStateSaved)
        {
            await RememberIndexAsync(updatedState, manifest, null);
        }

        return saved switch
        {
            TierStateSaved => new EvictDatabaseResponse(
                databaseKey,
                databaseName,
                StorageTier.Cold,
                snapshotKey,
                lastSeq,
                maxHlc,
                manifest.RawBytes,
                manifest.CompressedBytes,
                manifest.RawSha256,
                manifest.CompressedSha256,
                restoreEpoch,
                evictedAt),
            TierStorageFailure failure => failure,
        };
    }

    private async ValueTask<TierEvictOutcome> UploadSnapshotForEvictionAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        string rawSnapshotPath,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
        ReadManifestOutcome? priorManifest,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawSnapshotPath);
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled; configure TS_S3_* and TS_TIERED_ENABLED.");
        }

        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return invalid;
        }

        if (File.Exists(rawSnapshotPath) && new FileInfo(rawSnapshotPath).Length > _config.MaxSnapshotBytes)
        {
            return new TierStorageFailure(
                string.Create(CultureInfo.InvariantCulture, $"Database snapshot exceeds the {_config.MaxSnapshotBytes}-byte tiering limit."));
        }

        var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
        TierEvictOutcome? stale = epoch switch
        {
            long current when restoreEpoch < current =>
                new TierEvictConflict(databaseKey, "This node has not adopted the latest restore yet. Retry eviction after replication catches up."),
            long => null,
            TierStorageFailure failure => failure,
        };
        if (stale is { } deferred)
        {
            return deferred;
        }

        var tombstone = await _engine.GetDatabaseTombstoneAsync(databaseKey, cancellationToken);
        TierEvictOutcome? blocked = tombstone switch
        {
            DatabaseTombstone deleted when deleted.Hlc >= maxHlc =>
                new TierEvictConflict(databaseKey, "The snapshot does not contain changes newer than the database deletion."),
            DatabaseTombstone => null,
            DatabaseTombstoneMissing => null,
            StorageFailure failure => new TierStorageFailure($"Reading the database tombstone failed: {failure.Detail}"),
        };
        if (blocked is { } rejected)
        {
            return rejected;
        }

        var evictedAt = _timeProvider.GetUtcNow();
        var snapshotKey = SnapshotKey(NodeId, databaseKey, restoreEpoch, maxHlc, Ulid.NewUlid(evictedAt));
        var uploaded = await SnapshotStreamCodec.CompressAndUploadAsync(
            _s3,
            snapshotKey,
            rawSnapshotPath,
            new ObjectPutOptions(ContentType: SnapshotContentType, MaxBytes: _config.MaxSnapshotBytes, SkipSidecar: true),
            seekable: _config.DocumentIndexEnabled, cancellationToken);
        return uploaded switch
        {
            UploadedSnapshotInfo info => await PublishColdSnapshotAsync(
                databaseKey,
                projectId,
                databaseName,
                snapshotKey,
                rawSnapshotPath,
                info,
                lastSeq,
                maxHlc,
                restoreEpoch,
                evictedAt,
                priorManifest,
                cancellationToken),
            SnapshotCodecError error => new TierStorageFailure($"Snapshot compression failed: {error.Reason}"),
            StorageError { Code: StorageError.UploadBudgetExhaustedCode } =>
                new TierUploadRefused(databaseKey, _s3.Uploads?.RetryAt ?? _timeProvider.GetUtcNow()),
            StorageError putError => new TierStorageFailure($"Uploading {snapshotKey} failed: {putError.Code} {putError.Detail}"),
        };
    }

    public ValueTask<TierHydrateOutcome> HydrateUnderEngineLockAsync(
        string databaseKey,
        string destinationDbPath,
        DiskPace? pace,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationDbPath);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<TierHydrateOutcome>(new TierDisabled("Tiered storage is disabled."));
        }

        return HydrateUnlockedAsync(databaseKey, destinationDbPath, pace, cancellationToken);
    }

    public async ValueTask<TierHydrateOutcome> HydrateDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled.");
        }

        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return new TierNotInColdStore(invalid.DatabaseKey);
        }

        TierHydrateOutcome? fetched = null;
        var ensured = await _engine.EnsureLocalAsync(databaseKey,
            (key, destination, ct) => EngineTieringWiring.HydrateAsync(this, key, destination, result => fetched = result, null, ct),
            cancellationToken);
        if (fetched is { } source && source is TierSnapshotCorrupt or TierSnapshotStale or TierTombstoned)
        {
            return source;
        }

        return ensured switch
        {
            DbHydrated hydrated => new TierHydrated(hydrated.DatabaseKey, LocalDatabasePath(databaseKey), hydrated.SizeBytes, 0, string.Empty, 0, 0, hydrated.RestoreEpoch ?? 0),
            DbAlreadyLocal local => new TierAlreadyHot(local.DatabaseKey, LocalDatabasePath(databaseKey)),
            DbNotInColdStore missing => new TierNotInColdStore(missing.DatabaseKey),
            StorageFailure failure => new TierStorageFailure($"Hydrating {databaseKey} failed: {failure.Detail}"),
        };
    }

    public void Dispose()
    {
        DisposeCleanup();
        _snapshotGates.Dispose();
        _fetchGates.Dispose();
        _coldReads.Dispose();
    }

    private TierInvalidDatabase? ValidateDatabaseKey(string databaseKey) => ValidateDatabaseKey(NodeId, databaseKey);

    private static TierInvalidDatabase? ValidateDatabaseKey(string nodeId, string databaseKey)
    {
        if (PlatformStorage.IsPlatformEngineKey(databaseKey))
        {
            return new TierInvalidDatabase(databaseKey, "Internal platform databases are never tiered.");
        }

        if (!Identifiers.IsValidDocumentId(databaseKey)
            || StorageKeyRules.ValidateKey(SnapshotKey(nodeId, databaseKey, 0, 0, Ulid.Empty)) is not null)
        {
            return new TierInvalidDatabase(databaseKey, $"Database key '{databaseKey}' is not eligible for tiering.");
        }

        return null;
    }

    private async ValueTask<TierEvictOutcome> PublishColdSnapshotAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        string snapshotKey,
        string rawSnapshotPath,
        UploadedSnapshotInfo info,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
        DateTimeOffset evictedAt,
        ReadManifestOutcome? priorManifest,
        CancellationToken cancellationToken)
    {
        var previousRead = priorManifest ?? await ReadManifestAsync(ManifestKey(databaseKey), databaseKey, cancellationToken);
        if (previousRead is ManifestReadFailed readFailed)
        {
            await RemoveSnapshotOrEnqueueAsync(snapshotKey, cancellationToken);
            return new TierStorageFailure($"Reading the previous tier manifest failed: {readFailed.Message}");
        }

        var previous = previousRead switch
        {
            TieredManifest found => found,
            ManifestMissing => null,
            ManifestReadFailed => null,
        };

        var manifest = new TieredManifest(
            databaseKey,
            maxHlc,
            lastSeq,
            info.RawBytes,
            info.CompressedBytes,
            info.RawSha256,
            info.CompressedSha256,
            restoreEpoch,
            _engine.NodeId,
            evictedAt)
        {
            SnapshotKey = snapshotKey,
            Ranges = info.Ranges,
        };
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ServerJson.Options);
        var manifestPut = await _s3.PutBytesAsync(
            ManifestKey(databaseKey),
            manifestBytes,
            new ObjectPutOptions(ContentType: ManifestContentType, SkipSidecar: true, Upload: ObjectUploadClass.Finalizing),
            cancellationToken);
        var manifestFailure = manifestPut switch
        {
            ObjectPutResult => (TierStorageFailure?)null,
            StorageError manifestError => new TierStorageFailure($"Writing the tier manifest failed: {manifestError.Code} {manifestError.Detail}"),
        };
        if (manifestFailure is { } failedManifest)
        {
            await RemoveSnapshotOrEnqueueAsync(snapshotKey, cancellationToken);
            return failedManifest;
        }

        if (previous?.SnapshotKey is { Length: > 0 } stale
            && stale.StartsWith($"{NodePrefix(NodeId, databaseKey)}snapshots/", StringComparison.Ordinal)
            && !string.Equals(stale, snapshotKey, StringComparison.Ordinal))
        {
            await RemoveSnapshotOrEnqueueAsync(stale, cancellationToken);
            _engine.ForgetSnapshot(stale + ":");
            _indexedSnapshots.Remove(stale);
            _metadata.RemoveDatabase(databaseKey);
            _independentDeletes.Remove(stale);
            _blocks.RemovePrefix(stale + ":");
            if (previous.Documents is not null)
            {
                _blocks.RemovePrefix(stale + DocumentSuffix);
                await RemoveSnapshotOrEnqueueAsync(stale + DocumentSuffix, cancellationToken);
            }
        }

        var state = new DatabaseStorageState(
            databaseKey,
            projectId,
            databaseName,
            StorageTier.Cold,
            lastSeq,
            maxHlc,
            info.RawBytes,
            info.CompressedBytes,
            info.RawSha256,
            snapshotKey,
            evictedAt,
            _engine.NodeId,
            restoreEpoch)
        {
            NodeId = _engine.NodeId,
            ManifestKey = ManifestKey(databaseKey),
        };
        var saved = await _store.SaveAsync(state, cancellationToken);
        if (saved is TierStateSaved && await RememberIndexAsync(state, manifest, info.Directories) is { Ranges: not null })
        {
            await _metadata.SaveNavigationAsync(state, rawSnapshotPath, cancellationToken);
        }

        return saved switch
        {
            TierStateSaved => new EvictDatabaseResponse(
                databaseKey,
                databaseName,
                StorageTier.Cold,
                snapshotKey,
                lastSeq,
                maxHlc,
                info.RawBytes,
                info.CompressedBytes,
                info.RawSha256,
                info.CompressedSha256,
                restoreEpoch,
                evictedAt),
            TierStorageFailure failure => failure,
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateUnlockedAsync(
        string databaseKey,
        string destinationDbPath,
        DiskPace? pace,
        CancellationToken cancellationToken)
    {
        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return new TierNotInColdStore(invalid.DatabaseKey);
        }

        var destination = Path.GetFullPath(destinationDbPath);
        if (File.Exists(destination))
        {
            return new TierAlreadyHot(databaseKey, destination);
        }

        var manifestRead = await _s3.GetBytesAsync(ManifestKey(databaseKey), MaxManifestBytes, skipSidecar: true, cancellationToken);
        return manifestRead switch
        {
            ObjectBytes bytes => await HydrateFromManifestAsync(databaseKey, destination, bytes.Content, LegacySnapshotKey(databaseKey), pace, cancellationToken),
            ObjectNotFound => await HydrateLegacyAsync(databaseKey, destination, pace, cancellationToken),
            StorageError error => new TierStorageFailure($"Reading the tier manifest failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateLegacyAsync(string databaseKey, string destination, DiskPace? pace, CancellationToken cancellationToken)
    {
        var state = await _store.GetAsync(databaseKey, cancellationToken);
        var legacyCold = state switch
        {
            DatabaseStorageState found => found.Legacy && found.Tier == StorageTier.Cold,
            TierStateMissing => false,
            TierStorageFailure => false,
        };
        if (state is TierStorageFailure stateFailure)
        {
            return stateFailure;
        }

        if (!legacyCold)
        {
            return new TierNotInColdStore(databaseKey);
        }

        var manifestRead = await _s3.GetBytesAsync(LegacyManifestKey(databaseKey), MaxManifestBytes, skipSidecar: true, cancellationToken);
        return manifestRead switch
        {
            ObjectBytes bytes => await HydrateFromManifestAsync(databaseKey, destination, bytes.Content, LegacySnapshotKey(databaseKey), pace, cancellationToken),
            ObjectNotFound => new TierSnapshotCorrupt(databaseKey, "The legacy cold manifest is missing."),
            StorageError error => new TierStorageFailure($"Reading the legacy tier manifest failed: {error.Code} {error.Detail}"),
        };
    }

    private readonly record struct ManifestMissing;

    private readonly record struct ManifestReadFailed(string Message);

    private readonly union ReadManifestOutcome(TieredManifest, ManifestMissing, ManifestReadFailed);

    private async ValueTask<ReadManifestOutcome> ReadManifestAsync(string manifestKey, string databaseKey, CancellationToken cancellationToken)
    {
        var read = await _s3.GetBytesAsync(manifestKey, MaxManifestBytes, skipSidecar: true, cancellationToken);
        return read switch
        {
            ObjectBytes bytes => ParseManifest(databaseKey, bytes.Content) is { } parsed
                ? parsed
                : new ManifestReadFailed("The tier manifest is unreadable or does not match the database."),
            ObjectNotFound => new ManifestMissing(),
            StorageError error => new ManifestReadFailed($"{error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateFromManifestAsync(
        string databaseKey,
        string destination,
        byte[] manifestBytes,
        string fallbackSnapshotKey,
        DiskPace? pace,
        CancellationToken cancellationToken)
    {
        if (ParseManifest(databaseKey, manifestBytes) is not { } manifest)
        {
            return new TierSnapshotCorrupt(databaseKey, "The tier manifest is unreadable or does not match the database.");
        }

        var snapshotKey = manifest.SnapshotKey is { Length: > 0 } recorded ? recorded : fallbackSnapshotKey;
        var state = await _store.GetAsync(databaseKey, cancellationToken);
        TierHydrateOutcome? mismatch = state switch
        {
            DatabaseStorageState { Tier: StorageTier.Cold, Legacy: false } cold when
                !string.Equals(cold.S3Key, snapshotKey, StringComparison.Ordinal)
                || !string.Equals(cold.RawSha256, manifest.RawSha256, StringComparison.OrdinalIgnoreCase)
                || cold.RestoreEpoch != manifest.RestoreEpoch
                || cold.LastSeq != manifest.LastSeq
                || cold.MaxHlc != manifest.Hlc =>
                new TierSnapshotCorrupt(databaseKey, "The tier manifest does not match the recorded cold snapshot."),
            DatabaseStorageState => null,
            TierStateMissing => null,
            TierStorageFailure failure => failure,
        };
        if (mismatch is { } inconsistent)
        {
            return inconsistent;
        }

        var tombstone = await _engine.GetDatabaseTombstoneAsync(databaseKey, cancellationToken);
        TierHydrateOutcome? buried = tombstone switch
        {
            DatabaseTombstone found when found.Hlc >= manifest.Hlc => new TierTombstoned(databaseKey, found.Hlc, manifest.Hlc),
            DatabaseTombstone => null,
            DatabaseTombstoneMissing => null,
            StorageFailure failure => new TierStorageFailure($"Reading the database tombstone failed: {failure.Detail}"),
        };
        if (buried is { } stopped)
        {
            if (stopped is TierTombstoned)
            {
                await EnqueuePurgeAsync(NodePrefix(NodeId, databaseKey), "tombstoned cold snapshot", cancellationToken);
                var cleared = await _store.DeleteAsync(databaseKey, cancellationToken);
                return cleared switch
                {
                    TierStateSaved => stopped,
                    TierStorageFailure failure => new TierStorageFailure($"Clearing the tombstoned residency row failed: {failure.Message}"),
                };
            }

            return stopped;
        }

        var epoch = await _backups.GetAuthoritativeEpochAsync(databaseKey, cancellationToken);
        TierHydrateOutcome? rejected = epoch switch
        {
            long current when current > manifest.RestoreEpoch => new TierSnapshotStale(databaseKey, manifest.RestoreEpoch, current),
            long => null,
            BackupStorageFailure epochFailure => new TierStorageFailure($"Reading the restore epoch failed: {epochFailure.Message}"),
        };
        if (rejected is { } stop)
        {
            return stop;
        }

        var downloaded = await _codec.DownloadAndDecompressAsync(
            _s3,
            snapshotKey,
            destination,
            manifest.RawSha256,
            manifest.CompressedSha256,
            manifest.RawBytes,
            manifest.CompressedBytes,
            durable: false,
            pace,
            cancellationToken);
        return downloaded switch
        {
            DecompressedSnapshotInfo info when info.CompressedBytes != manifest.CompressedBytes =>
                RejectCompressedSize(manifest, info),
            DecompressedSnapshotInfo info when info.RawBytes != manifest.RawBytes =>
                RejectInflated(manifest, info),
            DecompressedSnapshotInfo info => CompleteHydration(manifest, info, pace is not null),
            Storage.SnapshotNotFound => new TierSnapshotCorrupt(databaseKey, "The tier manifest exists but the snapshot object is missing."),
            SnapshotCorrupt corrupt => new TierSnapshotCorrupt(databaseKey, corrupt.Reason),
            StorageError { Code: StorageError.TooLargeCode } =>
                new TierSnapshotCorrupt(databaseKey, "The snapshot object is larger than its manifest."),
            StorageError error => new TierStorageFailure($"Downloading the snapshot failed: {error.Code} {error.Detail}"),
        };
    }

    private static TierSnapshotCorrupt RejectCompressedSize(TieredManifest manifest, DecompressedSnapshotInfo info)
    {
        StorageStreams.DeleteQuietly(info.Path);
        return new TierSnapshotCorrupt(
            manifest.DatabaseKey,
            $"Snapshot is {info.CompressedBytes} bytes; manifest expects {manifest.CompressedBytes}.");
    }

    private static TierSnapshotCorrupt RejectInflated(TieredManifest manifest, DecompressedSnapshotInfo info)
    {
        StorageStreams.DeleteQuietly(info.Path);
        return new TierSnapshotCorrupt(
            manifest.DatabaseKey,
            $"Decompressed snapshot is {info.RawBytes} bytes; manifest expects {manifest.RawBytes}.");
    }

    private TierHydrated CompleteHydration(TieredManifest manifest, DecompressedSnapshotInfo info, bool copyOnly)
    {
        if (!copyOnly)
        {
            LogHydrated(_logger, manifest.DatabaseKey, info.RawBytes, manifest.CompressedBytes);
        }

        return new TierHydrated(
            manifest.DatabaseKey,
            info.Path,
            info.RawBytes,
            manifest.CompressedBytes,
            info.RawSha256,
            manifest.LastSeq,
            manifest.Hlc,
            manifest.RestoreEpoch);
    }

    private async ValueTask MarkHotLoggedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var marked = await _store.MarkHotAsync(databaseKey, cancellationToken);
        var failure = marked switch
        {
            TierStateSaved => null,
            TierStorageFailure stateFailure => stateFailure.Message,
        };
        if (failure is { } reason)
        {
            LogStateWriteFailed(_logger, databaseKey, reason);
        }
    }

    public async ValueTask MarkHydratedHotAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await MarkHotLoggedAsync(databaseKey, cancellationToken);
        _storageMigration?.Enqueue(databaseKey);
    }

    internal static TieredManifest? ParseManifest(string databaseKey, byte[] bytes)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<TieredManifest>(bytes, ServerJson.Options);
            return manifest is not null
                && string.Equals(manifest.DatabaseKey, databaseKey, StringComparison.Ordinal)
                && string.Equals(manifest.Format, TieredManifest.CurrentFormat, StringComparison.Ordinal)
                && manifest.RawBytes > 0
                && manifest.CompressedBytes > 0
                && manifest.RawSha256 is { Length: 64 }
                && manifest.CompressedSha256 is { Length: 64 }
                    ? manifest
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 7400, Level = LogLevel.Information, Message = "Tiered storage initialized (enabled: {Enabled}, storage-state cache capacity: {CacheCapacity})")]
    private static partial void LogInitialized(ILogger logger, bool enabled, int cacheCapacity);

    [LoggerMessage(EventId = 7401, Level = LogLevel.Information, Message = "Hydrated {DatabaseKey} from cold storage ({RawBytes} raw bytes, {CompressedBytes} compressed)")]
    private static partial void LogHydrated(ILogger logger, string databaseKey, long rawBytes, long compressedBytes);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Warning, Message = "Failed to persist storage state for {DatabaseKey}: {Reason}")]
    private static partial void LogStateWriteFailed(ILogger logger, string databaseKey, string reason);
}

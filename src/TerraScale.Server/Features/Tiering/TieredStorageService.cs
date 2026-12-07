using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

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

    private readonly TieredStorageConfig _config;
    private readonly ServerConfig _serverConfig;
    private readonly S3ObjectClient _s3;
    private readonly SqliteSnapshotCodec _codec;
    private readonly DocumentEngine _engine;
    private readonly TieredStorageStore _store;
    private readonly PendingS3TaskStore _pending;
    private readonly BackupStore _backups;
    private readonly PlatformEventBus _bus;
    private readonly LiveDatabasePin _livePins;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TieredStorageService> _logger;
    private readonly KeyedGatePool _gates = new();
    private Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>>? _localEvictor;
    private Action<string>? _evictedListener;
    private Func<string, long, bool>? _peerCatchUpChecker;

    public TieredStorageService(
        TieredStorageConfig config,
        ServerConfig serverConfig,
        S3ObjectClient s3,
        SqliteSnapshotCodec codec,
        DocumentEngine engine,
        TieredStorageStore store,
        PendingS3TaskStore pending,
        BackupStore backups,
        PlatformEventBus bus,
        LiveDatabasePin livePins,
        TimeProvider timeProvider,
        ILogger<TieredStorageService> logger)
    {
        ArgumentNullException.ThrowIfNull(livePins);
        _config = config;
        _serverConfig = serverConfig;
        _s3 = s3;
        _codec = codec;
        _engine = engine;
        _store = store;
        _pending = pending;
        _backups = backups;
        _bus = bus;
        _livePins = livePins;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public TieredStorageConfig Config => _config;

    public bool IsEnabled => _config.Enabled && _s3.IsEnabled;

    public string NodeId => _engine.NodeId;

    public string WorkDirectory => Path.Combine(_serverConfig.DataDirectory, "tiering", ".work");

    public static string LegacySnapshotKey(string databaseKey) => $"dbs/{databaseKey}/latest.sqlite.zst";

    public static string LegacyManifestKey(string databaseKey) => $"dbs/{databaseKey}/manifest.json";

    public static string NodePrefix(string nodeId, string databaseKey) => $"dbs/{nodeId}/{databaseKey}/";

    public static string ManifestKey(string nodeId, string databaseKey) => $"{NodePrefix(nodeId, databaseKey)}manifest.json";

    public static string SnapshotKey(string nodeId, string databaseKey, long restoreEpoch, long maxHlc, Ulid id) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{NodePrefix(nodeId, databaseKey)}snapshots/{restoreEpoch}-{maxHlc}-{id}.sqlite.zst");

    public string ManifestKey(string databaseKey) => ManifestKey(NodeId, databaseKey);

    public PendingS3TaskStore PendingTasks => _pending;

    public LiveDatabasePin LivePins => _livePins;

    public void SetPeerCatchUpChecker(Func<string, long, bool>? checker) => Volatile.Write(ref _peerCatchUpChecker, checker);

    public ValueTask<TierColdLookupOutcome> GetLocalColdAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.GetLocalColdAsync(databaseKey, cancellationToken);

    public ValueTask<TierStateLookupOutcome> GetStateAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.GetAsync(databaseKey, cancellationToken);

    public void InvalidateState(string databaseKey) => _store.Invalidate(databaseKey);

    public void SetEvictedListener(Action<string>? listener) => Volatile.Write(ref _evictedListener, listener);

    public string LocalDatabasePath(string databaseKey) => _engine.ResolveDatabasePath(databaseKey);

    public ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.MarkHotAsync(databaseKey, cancellationToken);

    public void UseLocalEvictor(Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>> evictor)
    {
        ArgumentNullException.ThrowIfNull(evictor);
        Volatile.Write(ref _localEvictor, evictor);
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

        var queue = await _pending.InitializeAsync(cancellationToken);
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
            SubscribeToPlatformEvents();
            LogInitialized(_logger, IsEnabled, TieredStorageStore.CacheCapacity);
        }

        return initialized;
    }

    public async ValueTask<TierEvictOutcome> UploadSnapshotForEvictionAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        string rawSnapshotPath,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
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

        Directory.CreateDirectory(WorkDirectory);
        var zstPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.sqlite.zst");
        try
        {
            var compressed = await _codec.CompressFileAsync(rawSnapshotPath, zstPath, cancellationToken);
            return compressed switch
            {
                CompressedSnapshotInfo info => await PublishColdSnapshotAsync(
                    databaseKey, projectId, databaseName, info, lastSeq, maxHlc, restoreEpoch, cancellationToken),
                SnapshotCodecError error => new TierStorageFailure($"Snapshot compression failed: {error.Reason}"),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(zstPath);
        }
    }

    public ValueTask<TierHydrateOutcome> HydrateUnderEngineLockAsync(
        string databaseKey,
        string destinationDbPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationDbPath);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<TierHydrateOutcome>(new TierDisabled("Tiered storage is disabled."));
        }

        return HydrateUnlockedAsync(databaseKey, destinationDbPath, cancellationToken);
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

        var ensured = await _engine.EnsureLocalAsync(databaseKey, cancellationToken);
        return ensured switch
        {
            DbHydrated hydrated => new TierHydrated(hydrated.DatabaseKey, LocalDatabasePath(databaseKey), hydrated.SizeBytes, 0, string.Empty, 0, 0, 0),
            DbAlreadyLocal local => new TierAlreadyHot(local.DatabaseKey, LocalDatabasePath(databaseKey)),
            DbNotInColdStore missing => new TierNotInColdStore(missing.DatabaseKey),
            StorageFailure failure => new TierStorageFailure($"Hydrating {databaseKey} failed: {failure.Detail}"),
        };
    }

    public void Dispose()
    {
        DisposeCleanup();
        _gates.Dispose();
    }

    private TierInvalidDatabase? ValidateDatabaseKey(string databaseKey) => ValidateDatabaseKey(NodeId, databaseKey);

    private static TierInvalidDatabase? ValidateDatabaseKey(string nodeId, string databaseKey)
    {
        if (string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return new TierInvalidDatabase(databaseKey, "The _system database is never tiered.");
        }

        if (!Identifiers.IsValidDocumentId(databaseKey)
            || S3KeyRules.ValidateKey(SnapshotKey(nodeId, databaseKey, 0, 0, Ulid.Empty)) is not null)
        {
            return new TierInvalidDatabase(databaseKey, $"Database key '{databaseKey}' is not eligible for tiering.");
        }

        return null;
    }

    private async ValueTask<TierEvictOutcome> PublishColdSnapshotAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        CompressedSnapshotInfo info,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        var evictedAt = _timeProvider.GetUtcNow();
        var snapshotKey = SnapshotKey(NodeId, databaseKey, restoreEpoch, maxHlc, Ulid.NewUlid(evictedAt));
        var previous = await ReadManifestAsync(ManifestKey(databaseKey), databaseKey, cancellationToken);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["sha256"] = info.CompressedSha256 };
        var put = await _s3.PutObjectAsync(snapshotKey, info.Path, SnapshotContentType, metadata, cancellationToken);
        var putFailure = put switch
        {
            S3ObjectPut => (TierStorageFailure?)null,
            S3Error putError => new TierStorageFailure($"Uploading {snapshotKey} failed: {putError.Code} {putError.Detail}"),
        };
        if (putFailure is { } failedPut)
        {
            return failedPut;
        }

        var head = await _s3.HeadObjectAsync(snapshotKey, cancellationToken);
        var verified = head switch
        {
            S3ObjectMeta meta when meta.SizeBytes == info.CompressedBytes => (TierStorageFailure?)null,
            S3ObjectMeta meta => new TierStorageFailure(
                $"Uploaded {snapshotKey} is {meta.SizeBytes} bytes; expected {info.CompressedBytes}."),
            S3NotFound => new TierStorageFailure($"Uploaded {snapshotKey} is not visible in object storage."),
            S3Error error => new TierStorageFailure($"Verifying {snapshotKey} failed: {error.Code} {error.Detail}"),
        };
        if (verified is { } verifyFailure)
        {
            return verifyFailure;
        }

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
        };
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ServerJson.Options);
        var manifestPut = await _s3.PutBytesAsync(ManifestKey(databaseKey), manifestBytes, ManifestContentType, cancellationToken);
        var manifestFailure = manifestPut switch
        {
            S3ObjectPut => (TierStorageFailure?)null,
            S3Error manifestError => new TierStorageFailure($"Writing the tier manifest failed: {manifestError.Code} {manifestError.Detail}"),
        };
        if (manifestFailure is { } failedManifest)
        {
            return failedManifest;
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
        if (saved is TierStateSaved && previous?.SnapshotKey is { Length: > 0 } stale && !string.Equals(stale, snapshotKey, StringComparison.Ordinal))
        {
            await RemoveSnapshotOrEnqueueAsync(stale, cancellationToken);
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

        var manifestRead = await _s3.GetBytesAsync(ManifestKey(databaseKey), MaxManifestBytes, cancellationToken);
        return manifestRead switch
        {
            S3ObjectBytes bytes => await HydrateFromManifestAsync(databaseKey, destination, bytes.Content, LegacySnapshotKey(databaseKey), cancellationToken),
            S3NotFound => await HydrateLegacyAsync(databaseKey, destination, cancellationToken),
            S3Error error => new TierStorageFailure($"Reading the tier manifest failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateLegacyAsync(string databaseKey, string destination, CancellationToken cancellationToken)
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

        var manifestRead = await _s3.GetBytesAsync(LegacyManifestKey(databaseKey), MaxManifestBytes, cancellationToken);
        return manifestRead switch
        {
            S3ObjectBytes bytes => await HydrateFromManifestAsync(databaseKey, destination, bytes.Content, LegacySnapshotKey(databaseKey), cancellationToken),
            S3NotFound => new TierSnapshotCorrupt(databaseKey, "The legacy cold manifest is missing."),
            S3Error error => new TierStorageFailure($"Reading the legacy tier manifest failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<TieredManifest?> ReadManifestAsync(string manifestKey, string databaseKey, CancellationToken cancellationToken)
    {
        var read = await _s3.GetBytesAsync(manifestKey, MaxManifestBytes, cancellationToken);
        return read switch
        {
            S3ObjectBytes bytes => ParseManifest(databaseKey, bytes.Content),
            S3NotFound => null,
            S3Error => null,
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateFromManifestAsync(
        string databaseKey,
        string destination,
        byte[] manifestBytes,
        string fallbackSnapshotKey,
        CancellationToken cancellationToken)
    {
        if (ParseManifest(databaseKey, manifestBytes) is not { } manifest)
        {
            return new TierSnapshotCorrupt(databaseKey, "The tier manifest is unreadable or does not match the database.");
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

        var epoch = await _backups.GetRestoreEpochAsync(databaseKey, cancellationToken);
        TierHydrateOutcome? rejected = epoch switch
        {
            RestoreEpochInfo current when current.Epoch > manifest.RestoreEpoch => new TierSnapshotStale(databaseKey, manifest.RestoreEpoch, current.Epoch),
            RestoreEpochInfo => null,
            BackupStorageFailure epochFailure => new TierStorageFailure($"Reading the restore epoch failed: {epochFailure.Message}"),
        };
        if (rejected is { } stop)
        {
            return stop;
        }

        var snapshotKey = manifest.SnapshotKey is { Length: > 0 } recorded ? recorded : fallbackSnapshotKey;
        Directory.CreateDirectory(WorkDirectory);
        var zstPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.download.zst");
        try
        {
            var limit = Math.Min(manifest.CompressedBytes, _config.MaxSnapshotBytes);
            var downloaded = await _s3.GetObjectToFileAsync(snapshotKey, zstPath, limit, cancellationToken);
            return downloaded switch
            {
                S3ObjectDownloaded file => await VerifyAndInflateAsync(manifest, file, destination, cancellationToken),
                S3NotFound => new TierSnapshotCorrupt(databaseKey, "The tier manifest exists but the snapshot object is missing."),
                S3Error { Code: S3Error.TooLargeCode } => new TierSnapshotCorrupt(databaseKey, "The snapshot object is larger than its manifest."),
                S3Error error => new TierStorageFailure($"Downloading the snapshot failed: {error.Code} {error.Detail}"),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(zstPath);
        }
    }

    private async ValueTask<TierHydrateOutcome> VerifyAndInflateAsync(
        TieredManifest manifest,
        S3ObjectDownloaded file,
        string destination,
        CancellationToken cancellationToken)
    {
        if (file.SizeBytes != manifest.CompressedBytes)
        {
            return new TierSnapshotCorrupt(
                manifest.DatabaseKey,
                $"Snapshot is {file.SizeBytes} bytes; manifest expects {manifest.CompressedBytes}.");
        }

        var sha = file.Sha256.Length > 0 ? file.Sha256 : await S3Streams.HashFileAsync(file.FilePath, cancellationToken);
        if (!string.Equals(sha, manifest.CompressedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new TierSnapshotCorrupt(
                manifest.DatabaseKey,
                $"Snapshot SHA-256 {sha} does not match manifest {manifest.CompressedSha256}.");
        }

        var limit = Math.Min(manifest.RawBytes, _config.MaxSnapshotBytes);
        var inflated = await _codec.DecompressAndVerifyAsync(file.FilePath, destination, manifest.RawSha256, limit, cancellationToken);
        return inflated switch
        {
            DecompressedSnapshotInfo info when info.RawBytes == manifest.RawBytes =>
                CompleteHydration(manifest, info),
            DecompressedSnapshotInfo info => RejectInflated(manifest, info),
            SnapshotCorrupt corrupt => new TierSnapshotCorrupt(manifest.DatabaseKey, corrupt.Reason),
        };
    }

    private static TierSnapshotCorrupt RejectInflated(TieredManifest manifest, DecompressedSnapshotInfo info)
    {
        S3Streams.DeleteQuietly(info.Path);
        return new TierSnapshotCorrupt(
            manifest.DatabaseKey,
            $"Decompressed snapshot is {info.RawBytes} bytes; manifest expects {manifest.RawBytes}.");
    }

    private TierHydrated CompleteHydration(TieredManifest manifest, DecompressedSnapshotInfo info)
    {
        LogHydrated(_logger, manifest.DatabaseKey, info.RawBytes, manifest.CompressedBytes);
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

    public ValueTask MarkHydratedHotAsync(string databaseKey, CancellationToken cancellationToken) =>
        MarkHotLoggedAsync(databaseKey, cancellationToken);

    private static TieredManifest? ParseManifest(string databaseKey, byte[] bytes)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<TieredManifest>(bytes, ServerJson.Options);
            return manifest is not null
                && string.Equals(manifest.DatabaseKey, databaseKey, StringComparison.Ordinal)
                && string.Equals(manifest.Format, TieredManifest.CurrentFormat, StringComparison.Ordinal)
                && manifest.RawBytes > 0
                && manifest.CompressedBytes > 0
                && manifest.RawSha256.Length == 64
                && manifest.CompressedSha256.Length == 64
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

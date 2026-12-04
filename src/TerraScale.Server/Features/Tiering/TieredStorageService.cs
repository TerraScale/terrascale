using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredStorageService : IDisposable
{
    public const string SnapshotContentType = "application/zstd";

    public const string ManifestContentType = "application/json";

    public const long MaxManifestBytes = 64 * 1024;

    private readonly TieredStorageConfig _config;
    private readonly ServerConfig _serverConfig;
    private readonly S3ObjectClient _s3;
    private readonly SqliteSnapshotCodec _codec;
    private readonly DocumentEngine _engine;
    private readonly TieredStorageStore _store;
    private readonly BackupStore _backups;
    private readonly PlatformEventBus _bus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TieredStorageService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastAccess = new(StringComparer.Ordinal);
    private Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>> _localEvictor;

    public TieredStorageService(
        TieredStorageConfig config,
        ServerConfig serverConfig,
        S3ObjectClient s3,
        SqliteSnapshotCodec codec,
        DocumentEngine engine,
        TieredStorageStore store,
        BackupStore backups,
        PlatformEventBus bus,
        TimeProvider timeProvider,
        ILogger<TieredStorageService> logger)
    {
        _config = config;
        _serverConfig = serverConfig;
        _s3 = s3;
        _codec = codec;
        _engine = engine;
        _store = store;
        _backups = backups;
        _bus = bus;
        _timeProvider = timeProvider;
        _logger = logger;
        _localEvictor = DefaultLocalEvictAsync;
    }

    public TieredStorageConfig Config => _config;

    public bool IsEnabled => _config.Enabled && _s3.IsEnabled;

    public string NodeId => _engine.NodeId;

    public string WorkDirectory => Path.Combine(_serverConfig.DataDirectory, "tiering", ".work");

    public static string SnapshotKey(string databaseKey) => $"dbs/{databaseKey}/latest.sqlite.zst";

    public static string ManifestKey(string databaseKey) => $"dbs/{databaseKey}/manifest.json";

    public bool IsCold(string databaseKey) => _store.IsCold(databaseKey);

    public string LocalDatabasePath(string databaseKey)
    {
        var safe = databaseKey.Replace('/', '_').Replace('\\', '_');
        return Path.Combine(_serverConfig.DataDirectory, "dbs", $"{safe}.db");
    }

    public ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken) =>
        _store.MarkHotAsync(databaseKey, cancellationToken);

    public void UseLocalEvictor(Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>> evictor)
    {
        ArgumentNullException.ThrowIfNull(evictor);
        Volatile.Write(ref _localEvictor, evictor);
    }

    public void NoteAccess(string databaseKey)
    {
        if (!string.IsNullOrEmpty(databaseKey))
        {
            _lastAccess[databaseKey] = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        }
    }

    public async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var epochs = await _backups.InitializeAsync(cancellationToken);
        if (epochs is BackupStorageFailure epochFailure)
        {
            return new TierStorageFailure(epochFailure.Message);
        }

        var initialized = await _store.InitializeAsync(cancellationToken);
        if (initialized is TierStateSaved)
        {
            SubscribeToPlatformEvents();
            LogInitialized(_logger, IsEnabled, _store.ColdCount);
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
        var zstPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid()}.sqlite.zst");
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

    public async ValueTask<TierHydrateOutcome> HydrateToFileAsync(
        string databaseKey,
        string destinationDbPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationDbPath);
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled.");
        }

        var gate = Gate(databaseKey);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await HydrateUnlockedAsync(databaseKey, destinationDbPath, markHot: true, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<TierHydrateOutcome> HydrateDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled.");
        }

        var gate = Gate(databaseKey);
        await gate.WaitAsync(cancellationToken);
        var stagingPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid()}.hydrate.sqlite");
        try
        {
            var localPath = LocalDatabasePath(databaseKey);
            if (File.Exists(localPath))
            {
                return new TierAlreadyHot(databaseKey, localPath);
            }

            var staged = await HydrateUnlockedAsync(databaseKey, stagingPath, markHot: false, cancellationToken);
            return staged switch
            {
                TierHydrated hydrated => await ImportHydratedAsync(hydrated, localPath, cancellationToken),
                TierNotInColdStore missing => missing,
                TierAlreadyHot hot => hot,
                TierSnapshotCorrupt corrupt => corrupt,
                TierSnapshotStale stale => stale,
                TierDisabled disabled => disabled,
                TierStorageFailure failure => failure,
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(stagingPath);
            gate.Release();
        }
    }

    public void Dispose()
    {
        DisposeCleanup();
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }

        _gates.Clear();
    }

    private static TierInvalidDatabase? ValidateDatabaseKey(string databaseKey)
    {
        if (string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return new TierInvalidDatabase(databaseKey, "The _system database is never tiered.");
        }

        if (!Identifiers.IsValidDocumentId(databaseKey) || S3KeyRules.ValidateKey(SnapshotKey(databaseKey)) is not null)
        {
            return new TierInvalidDatabase(databaseKey, $"Database key '{databaseKey}' is not eligible for tiering.");
        }

        return null;
    }

    private SemaphoreSlim Gate(string databaseKey) =>
        _gates.GetOrAdd(databaseKey, static _ => new SemaphoreSlim(1, 1));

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
        var snapshotKey = SnapshotKey(databaseKey);
        var put = await _s3.PutObjectAsync(snapshotKey, info.Path, SnapshotContentType, null, cancellationToken);
        if (put is S3Error putError)
        {
            return new TierStorageFailure($"Uploading {snapshotKey} failed: {putError.Code} {putError.Detail}");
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

        var evictedAt = _timeProvider.GetUtcNow();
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
            evictedAt);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ServerJson.Options);
        var manifestPut = await _s3.PutBytesAsync(ManifestKey(databaseKey), manifestBytes, ManifestContentType, cancellationToken);
        if (manifestPut is S3Error manifestError)
        {
            return new TierStorageFailure($"Writing the tier manifest failed: {manifestError.Code} {manifestError.Detail}");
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
            restoreEpoch);
        var saved = await _store.SaveAsync(state, cancellationToken);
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
        bool markHot,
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
            S3ObjectBytes bytes => await HydrateFromManifestAsync(databaseKey, destination, bytes.Content, markHot, cancellationToken),
            S3NotFound => new TierNotInColdStore(databaseKey),
            S3Error error => new TierStorageFailure($"Reading the tier manifest failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<TierHydrateOutcome> HydrateFromManifestAsync(
        string databaseKey,
        string destination,
        byte[] manifestBytes,
        bool markHot,
        CancellationToken cancellationToken)
    {
        if (ParseManifest(databaseKey, manifestBytes) is not { } manifest)
        {
            return new TierSnapshotCorrupt(databaseKey, "The tier manifest is unreadable or does not match the database.");
        }

        var epoch = await _backups.GetRestoreEpochAsync(databaseKey, cancellationToken);
        if (epoch is BackupStorageFailure epochFailure)
        {
            return new TierStorageFailure($"Reading the restore epoch failed: {epochFailure.Message}");
        }

        if (epoch is RestoreEpochInfo current && current.Epoch > manifest.RestoreEpoch)
        {
            return new TierSnapshotStale(databaseKey, manifest.RestoreEpoch, current.Epoch);
        }

        Directory.CreateDirectory(WorkDirectory);
        var zstPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid()}.download.zst");
        try
        {
            var limit = Math.Min(manifest.CompressedBytes, _config.MaxSnapshotBytes);
            var downloaded = await _s3.GetObjectToFileAsync(SnapshotKey(databaseKey), zstPath, limit, cancellationToken);
            return downloaded switch
            {
                S3ObjectDownloaded file => await VerifyAndInflateAsync(manifest, file, destination, markHot, cancellationToken),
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
        bool markHot,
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
                await CompleteHydrationAsync(manifest, info, markHot, cancellationToken),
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

    private async ValueTask<TierHydrateOutcome> CompleteHydrationAsync(
        TieredManifest manifest,
        DecompressedSnapshotInfo info,
        bool markHot,
        CancellationToken cancellationToken)
    {
        if (markHot)
        {
            await MarkHotLoggedAsync(manifest.DatabaseKey, cancellationToken);
        }

        NoteAccess(manifest.DatabaseKey);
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

    private async ValueTask<TierHydrateOutcome> ImportHydratedAsync(
        TierHydrated hydrated,
        string localPath,
        CancellationToken cancellationToken)
    {
        var imported = await _engine.ImportSnapshotAsync(hydrated.DatabaseKey, hydrated.Path, null, cancellationToken);
        return imported switch
        {
            SnapshotImported => await MarkImportedHotAsync(hydrated, localPath, cancellationToken),
            SnapshotImportRejected rejected => new TierAlreadyHot(rejected.DatabaseKey, localPath),
            StorageFailure failure => new TierStorageFailure($"Importing the hydrated snapshot failed: {failure.Detail}"),
        };
    }

    private async ValueTask<TierHydrateOutcome> MarkImportedHotAsync(
        TierHydrated hydrated,
        string localPath,
        CancellationToken cancellationToken)
    {
        await MarkHotLoggedAsync(hydrated.DatabaseKey, cancellationToken);
        return hydrated with { Path = localPath };
    }

    private async ValueTask MarkHotLoggedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var marked = await _store.MarkHotAsync(databaseKey, cancellationToken);
        if (marked is TierStorageFailure failure)
        {
            LogStateWriteFailed(_logger, databaseKey, failure.Message);
        }
    }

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

    [LoggerMessage(EventId = 7400, Level = LogLevel.Information, Message = "Tiered storage initialized (enabled: {Enabled}, cold databases on this node: {ColdCount})")]
    private static partial void LogInitialized(ILogger logger, bool enabled, int coldCount);

    [LoggerMessage(EventId = 7401, Level = LogLevel.Information, Message = "Hydrated {DatabaseKey} from cold storage ({RawBytes} raw bytes, {CompressedBytes} compressed)")]
    private static partial void LogHydrated(ILogger logger, string databaseKey, long rawBytes, long compressedBytes);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Warning, Message = "Failed to persist storage state for {DatabaseKey}: {Reason}")]
    private static partial void LogStateWriteFailed(ILogger logger, string databaseKey, string reason);
}

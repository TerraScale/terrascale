using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Health;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService : IDisposable, IServerInitializer
{
    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            BackupStoreReady => new StartupReady(),
            BackupStorageFailure failure => new StartupFailed("Backups", failure.Message),
        };
    public const int MaxLabelLength = 200;

    private static readonly int SnapshotSlotCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    private readonly KeyedGatePool _databaseGates = new();
    private readonly SemaphoreSlim _snapshotSlot = new(SnapshotSlotCount, SnapshotSlotCount);

    private static bool HasSnapshotSpace(string directory, long bytes) =>
        ReadinessProbe.FreeSpace(directory) is { } disk
        && bytes >= 0
        && disk.AvailableBytes - bytes >= Math.Max(ReadinessProbe.MinFreeBytes, disk.TotalBytes / 20);

    private const int PurgeListBatch = 1000;

    private const int MaxPurgePages = 10_000;

    private static readonly TimeSpan FailureCleanupTimeout = TimeSpan.FromSeconds(15);

    private readonly BackupConfig _config;
    private readonly BackupStore _store;
    private readonly BackupObjectStorage _storage;
    private readonly SnapshotStreamCodec _codec;
    private readonly DocumentEngine _engine;
    private readonly PlatformEventBus _bus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackupService> _logger;
    private readonly TieredStorageService? _tiering;
    private readonly SystemStore? _system;
    private readonly Consistency.StrongAuthority? _strong;
    private readonly CleanupTracker _cleanup = new();
    private readonly Lock _subscriptionLock = new();
    private IDisposable? _subscription;
    private Func<string, string, long, CancellationToken, ValueTask<BackupApplyOutcome>> _restoreApplier;

    public BackupService(
        BackupConfig config,
        BackupStore store,
        BackupObjectStorage storage,
        SnapshotStreamCodec codec,
        DocumentEngine engine,
        PlatformEventBus bus,
        TimeProvider timeProvider,
        ILogger<BackupService> logger,
        TieredStorageService? tiering = null,
        SystemStore? system = null,
        Consistency.StrongAuthority? strong = null)
    {
        _config = config;
        _store = store;
        _storage = storage;
        _codec = codec;
        _engine = engine;
        _bus = bus;
        _timeProvider = timeProvider;
        _logger = logger;
        _tiering = tiering;
        _system = system;
        _strong = strong;
        _restoreApplier = DefaultApplyAsync;
    }

    public BackupConfig Config => _config;

    public void UseRestoreApplier(Func<string, string, long, CancellationToken, ValueTask<BackupApplyOutcome>> applier)
    {
        ArgumentNullException.ThrowIfNull(applier);
        Volatile.Write(ref _restoreApplier, applier);
    }

    public async ValueTask<BackupStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_config.WorkDirectory);
        SweepWorkDirectory();
        SweepRestoreStagingFiles();
        var initialized = await _store.InitializeAsync(cancellationToken);
        var ready = initialized switch
        {
            BackupStoreReady => true,
            BackupStorageFailure => false,
        };
        if (ready)
        {
            lock (_subscriptionLock)
            {
                _subscription ??= _bus.Subscribe(OnPlatformEvent);
            }

            LogInitialized(_logger, _storage.Backend, _config.Directory);
        }

        return initialized;
    }

    public ValueTask<BackupListOutcome> ListBackupsAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        _store.ListAsync(projectId, databaseName, cancellationToken);

    public ValueTask<BackupCreateOutcome> CreateBackupAsync(
        string projectId,
        string databaseName,
        string? label,
        CancellationToken cancellationToken) =>
        CreateBackupInternalAsync(projectId, databaseName, label, allowReservedLabel: false, cancellationToken);

    private async ValueTask<BackupCreateOutcome> CreateBackupInternalAsync(
        string projectId,
        string databaseName,
        string? label,
        bool allowReservedLabel,
        CancellationToken cancellationToken)
    {
        var trimmedLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (trimmedLabel is { Length: > MaxLabelLength } || (trimmedLabel?.Any(char.IsControl) ?? false))
        {
            return new BackupInvalid($"Label must be at most {MaxLabelLength} printable characters.");
        }

        if (!allowReservedLabel && string.Equals(trimmedLabel, "scheduled", StringComparison.OrdinalIgnoreCase))
        {
            return new BackupInvalid("Label 'scheduled' is reserved for automatic scheduled backups.");
        }

        if (PlatformIdentity.IsProtectedDatabase(projectId, databaseName))
        {
            return new BackupConflict("The internal system database cannot be backed up through project snapshots.");
        }

        var databaseKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        await using var databaseGate = await _databaseGates.AcquireAsync(databaseKey, cancellationToken);
        if (!await _snapshotSlot.WaitAsync(0, cancellationToken))
        {
            return new BackupConflict("A backup or restore is already running on this node.");
        }

        try
        {
            return await ExportBackupAsync(projectId, databaseName, databaseKey, trimmedLabel, allowReservedLabel, cancellationToken);
        }
        finally
        {
            _snapshotSlot.Release();
        }
    }

    private async ValueTask<BackupCreateOutcome> ExportBackupAsync(
        string projectId, string databaseName, string databaseKey, string? trimmedLabel, bool scheduled, CancellationToken cancellationToken)
    {
        var databaseId = PlatformIdentity.IsPlatformProject(projectId)
            ? null
            : await FindDatabaseIdAsync(projectId, databaseName, cancellationToken);
        if (!PlatformIdentity.IsPlatformProject(projectId) && databaseId is null)
        {
            return new BackupConflict($"Database '{databaseName}' no longer exists.");
        }

        var counted = await CountCompletedAsync(projectId, databaseName, manualOnly: scheduled, cancellationToken);
        BackupCreateOutcome? cap = counted switch
        {
            long count when count >= _config.MaxPerDatabase =>
                new BackupConflict($"Database already has {_config.MaxPerDatabase} backups (TS_BACKUPS_MAX_PER_DB); delete an older backup first."),
            long => null,
            BackupStorageFailure failure => failure,
        };
        if (cap is { } capped)
        {
            return capped;
        }

        if (_storage.Client.RefuseBackgroundUpload(await EstimateUploadBytesAsync(databaseKey, cancellationToken)) is not null)
        {
            return UploadRefused();
        }

        var resting = scheduled && _tiering is { IsEnabled: true } && !_engine.DatabaseExists(databaseKey);
        EnsureLocalOutcome local = resting ? new DbAlreadyLocal(databaseKey) : await _engine.EnsureLocalAsync(databaseKey, cancellationToken);
        BackupCreateOutcome? unavailable = local switch
        {
            DbAlreadyLocal or DbHydrated => null,
            DbNotInColdStore => new BackupConflict("Database has no data to back up yet.", EmptyDatabase: true),
            StorageFailure failure => new BackupStorageFailure($"Loading the database from cold storage failed: {failure.Detail}"),
        };
        if (unavailable is { } error)
        {
            return error;
        }

        var backupId = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        Directory.CreateDirectory(_config.WorkDirectory);
        var rawPath = Path.Combine(_config.WorkDirectory, $"{backupId}.sqlite");
        try
        {
            var source = new FileInfo(_engine.ResolveDatabasePath(databaseKey));
            var wal = new FileInfo(source.FullName + "-wal");
            var required = resting
                ? await EstimateUploadBytesAsync(databaseKey, cancellationToken)
                : (source.Exists ? source.Length : 0) + (wal.Exists ? wal.Length : 0);
            if (!HasSnapshotSpace(_config.WorkDirectory, required))
            {
                return new BackupStorageFailure("Insufficient free disk space for a safe database snapshot.");
            }

            var pace = scheduled ? new DiskPace(_timeProvider) : null;
            var exported = resting && _tiering is { } tiering
                ? await CopyRestingAsync(tiering, databaseKey, rawPath, pace, cancellationToken)
                : await _engine.ExportCustomerBackupAsync(databaseKey, rawPath, pace is null ? null : pace.WroteAsync, cancellationToken);
            return exported switch
            {
                SnapshotExported snapshot when snapshot.SizeBytes > _config.MaxBytes =>
                    new BackupTooLarge($"Database snapshot is {snapshot.SizeBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}."),
                SnapshotExported snapshot => await UploadSnapshotWithIncrementalAsync(
                    new BackupTarget(backupId, projectId, databaseName, databaseKey, databaseId, trimmedLabel), snapshot, cancellationToken),
                Engine.Replication.SnapshotNotFound => new BackupConflict("Database has no data to back up yet.", EmptyDatabase: true),
                StorageFailure failure => new BackupStorageFailure($"Exporting the snapshot failed: {failure.Detail}"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BackupStorageFailure("Cannot access snapshot storage.");
        }
        finally
        {
            StorageStreams.DeleteQuietly(rawPath);
        }
    }

    private static async ValueTask<ExportSnapshotOutcome> CopyRestingAsync(
        TieredStorageService tiering, string databaseKey, string rawPath, DiskPace? pace, CancellationToken cancellationToken)
    {
        TierHydrateOutcome? source = null;
        var copied = await EngineTieringWiring.HydrateAsync(tiering, databaseKey, rawPath, found => source = found, pace, cancellationToken);
        if (copied is StorageFailure failure)
        {
            return new StorageFailure($"Its resting copy cannot be used: {failure.Detail}");
        }

        if (source is not TierHydrated copy)
        {
            return new Engine.Replication.SnapshotNotFound(databaseKey);
        }

        return await DocumentEngine.ForgetDeleteEffectsInCopyAsync(rawPath, cancellationToken) is { } unscrubbed
            ? unscrubbed
            : new SnapshotExported(rawPath, new FileInfo(rawPath).Length, copy.LastSeq, copy.Hlc, copy.RestoreEpoch);
    }

    private BackupUploadRefused UploadRefused() => new(_storage.Client.Uploads?.RetryAt ?? _timeProvider.GetUtcNow());

    private async ValueTask<long> EstimateUploadBytesAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (new FileInfo(_engine.ResolveDatabasePath(databaseKey)) is { Exists: true } local)
        {
            return local.Length;
        }

        return _tiering is null
            ? 0
            : await _tiering.GetStateAsync(databaseKey, cancellationToken) switch
            {
                DatabaseStorageState cold => cold.RawBytes,
                TierStateMissing => 0,
                TierStorageFailure => 0,
            };
    }

    public async ValueTask<BackupDownloadOutcome> OpenBackupDownloadAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        var databaseKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        await using var databaseGate = await _databaseGates.AcquireAsync(databaseKey, cancellationToken);
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
            BackupInfo { Status: BackupStatus.Completed } info when IsIncremental(info) => await OpenIncrementalDownloadAsync(info, cancellationToken),
            BackupInfo { Status: BackupStatus.Completed } info => await OpenDownloadAsync(info, cancellationToken),
            BackupInfo info => new BackupConflict($"Backup '{info.Id}' has status '{info.Status}' and cannot be downloaded."),
            BackupNotFound missing => missing,
            BackupStorageFailure failure => failure,
        };
    }

    public async ValueTask<BackupDeleteOutcome> DeleteBackupAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        var databaseKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        await using var databaseGate = await _databaseGates.AcquireAsync(databaseKey, cancellationToken);
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
            BackupInfo info => await DeleteFoundLockedAsync(info, cancellationToken),
            BackupNotFound missing => missing,
            BackupStorageFailure failure => failure,
        };
    }

    public void Dispose()
    {
        lock (_subscriptionLock)
        {
            _subscription?.Dispose();
            _subscription = null;
        }

        _cleanup.Dispose();
        _snapshotSlot.Dispose();
        _databaseGates.Dispose();
    }

    private async ValueTask<BackupCreateOutcome> PersistBackupRecordAsync(
        BackupTarget target,
        BackupRecord record,
        string? indexKey)
    {
        BackupInsertOutcome inserted;
        await using (var lifecycleGate = _system is null
            ? null
            : await _system.AcquireDatabaseLifecycleGateAsync(target.ProjectId, target.DatabaseName, CancellationToken.None))
        {
            if (target.DatabaseId is { } expectedDatabaseId)
            {
                var currentDatabaseId = await FindDatabaseIdAsync(target.ProjectId, target.DatabaseName, CancellationToken.None);
                if (!string.Equals(currentDatabaseId, expectedDatabaseId, StringComparison.Ordinal))
                {
                    await DeleteObjectQuietlyAsync(record.ObjectKey);
                    await DeleteObjectQuietlyAsync(indexKey);
                    return new BackupConflict("Database was deleted or recreated while the backup was uploading.");
                }
            }

            inserted = await _store.InsertAsync(record, CancellationToken.None);
        }

        return inserted switch
        {
            BackupInfo created => Completed(created),
            BackupStorageFailure failure => await DiscardObjectsAsync(record.ObjectKey, indexKey, failure),
        };
    }

    private async ValueTask<BackupCreateOutcome> DiscardTooLargeAsync(
        string objectKey,
        long compressedBytes)
    {
        using var timeout = new CancellationTokenSource(FailureCleanupTimeout, _timeProvider);
        await _storage.Client.DeleteAsync(objectKey, timeout.Token);
        return new BackupTooLarge($"Compressed backup is {compressedBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}.");
    }

    private async ValueTask<BackupCreateOutcome> RecordUploadFailureAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        string objectKey,
        string reason)
    {
        var failed = new BackupRecord(
            target.BackupId,
            target.ProjectId,
            target.DatabaseName,
            target.DatabaseKey,
            BackupStatus.Failed,
            _storage.Backend,
            objectKey,
            snapshot.SizeBytes,
            0,
            null,
            null,
            snapshot.LastSeq,
            snapshot.MaxHlc,
            _engine.NodeId,
            target.Label);
        await RecordFailureAsync(failed);
        return new BackupStorageFailure(reason);
    }

    private async ValueTask RecordFailureAsync(BackupRecord failed)
    {
        using var timeout = new CancellationTokenSource(FailureCleanupTimeout, _timeProvider);
        var cancellationToken = timeout.Token;
        var inserted = await _store.InsertAsync(failed, cancellationToken);
        var insertFailure = inserted switch
        {
            BackupInfo => null,
            BackupStorageFailure failure => failure.Message,
        };
        if (insertFailure is { } message)
        {
            LogRecordFailed(_logger, failed.Id, message);
        }

        await _storage.Client.DeleteAsync(failed.ObjectKey, cancellationToken);
        _bus.Publish(new BackupFailedEvent(failed.ProjectId, failed.DatabaseName, failed.Id, insertFailure ?? "upload failed", _timeProvider.GetUtcNow()));
    }

    private async ValueTask<BackupCreateOutcome> DiscardObjectsAsync(string objectKey, string? indexKey, BackupStorageFailure failure)
    {
        using var timeout = new CancellationTokenSource(FailureCleanupTimeout, _timeProvider);
        await _storage.Client.DeleteAsync(objectKey, timeout.Token);
        if (!string.IsNullOrEmpty(indexKey))
        {
            await _storage.Client.DeleteAsync(indexKey, timeout.Token);
        }

        return failure;
    }

    private BackupInfo Completed(BackupInfo created)
    {
        _bus.Publish(new BackupCompletedEvent(
            created.ProjectId,
            created.DatabaseName,
            created.ObjectKey,
            created.RawBytes,
            created.CompressedBytes,
            created.RawSha256 ?? string.Empty,
            _timeProvider.GetUtcNow()));
        LogCreated(_logger, created.Id, created.DatabaseKey, created.CompressedBytes);
        return created;
    }

    private async ValueTask<BackupDownloadOutcome> OpenDownloadAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        if (info.CompressedSha256 is not { Length: > 0 } expectedSha)
        {
            return new BackupCorrupt($"Backup '{info.Id}' has no recorded checksum.");
        }

        var fileName = $"{info.DatabaseName}-{info.Id}.snapshot.zst";
        if (_storage.Client.TryGetLocalPath(info.ObjectKey, out var localPath))
        {
            try
            {
                var fileInfo = new FileInfo(localPath);
                if (!fileInfo.Exists)
                {
                    return new BackupCorrupt($"Backup object '{info.ObjectKey}' is missing from storage.");
                }

                if (fileInfo.Length != info.CompressedBytes)
                {
                    return new BackupCorrupt($"Backup object is {fileInfo.Length} bytes; expected {info.CompressedBytes}.");
                }

                if (!await BackupDownload.VerifyLocalFileAsync(localPath, info.CompressedBytes, expectedSha, cancellationToken))
                {
                    return new BackupCorrupt($"Backup object '{info.ObjectKey}' failed checksum verification.");
                }

                return BackupDownload.ForLocalFile(localPath, info.CompressedBytes, expectedSha, fileName, preVerified: true);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new BackupCorrupt($"Backup object '{info.ObjectKey}' is missing from storage.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new BackupStorageFailure($"Opening the backup failed: {ex.Message}");
            }
        }

        var opened = await _storage.Client.OpenReadAsync(
            info.ObjectKey,
            new ObjectGetOptions(MaxBytes: info.CompressedBytes, SkipSidecar: true),
            cancellationToken);
        return opened switch
        {
            ObjectStreamReader stream when stream.Head.SizeBytes != info.CompressedBytes => await RejectStreamAsync(
                stream, new BackupCorrupt($"Backup object is {stream.Head.SizeBytes} bytes; expected {info.CompressedBytes}.")),
            ObjectStreamReader stream => new BackupDownload(
                stream.Content,
                stream.Head.SizeBytes,
                expectedSha,
                fileName,
                stream),
            ObjectNotFound => new BackupCorrupt($"Backup object '{info.ObjectKey}' is missing from storage."),
            ObjectNotModified => new BackupStorageFailure($"Opening the backup returned unexpected NotModified for '{info.ObjectKey}'."),
            ObjectPreconditionFailed => new BackupStorageFailure($"Opening the backup returned unexpected PreconditionFailed for '{info.ObjectKey}'."),
            ObjectRangeNotSatisfiable => new BackupStorageFailure($"Opening the backup returned unexpected RangeNotSatisfiable for '{info.ObjectKey}'."),
            StorageError { Code: StorageError.TooLargeCode } => new BackupCorrupt("Backup object is larger than its recorded size."),
            StorageError error => new BackupStorageFailure($"Opening the backup failed: {error.Code} {error.Detail}"),
        };
    }

    private static async ValueTask<BackupDownloadOutcome> RejectStreamAsync(ObjectStreamReader stream, BackupCorrupt corrupt)
    {
        await stream.DisposeAsync();
        return corrupt;
    }

    private async ValueTask<BackupDeleteOutcome> DeleteFoundLockedAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        if (info.Status == BackupStatus.Completed
            && await DetachDependentChildrenAsync(info, cancellationToken) is { } detachFailure)
        {
            return detachFailure;
        }

        var deleted = await _storage.Client.DeleteAsync(info.ObjectKey, cancellationToken);
        var deleteFailure = deleted switch
        {
            ObjectDeleted => (BackupStorageFailure?)null,
            StorageError error => new BackupStorageFailure($"Deleting {info.ObjectKey} failed: {error.Code} {error.Detail}"),
        };
        if (deleteFailure is { } failed)
        {
            return failed;
        }

        if (_config.IncrementalEnabled || IsIncremental(info))
        {
            var indexKey = BackupObjectStorage.IndexObjectKey(info.ProjectId, info.DatabaseName, info.Id);
            _ = await _storage.Client.DeleteAsync(indexKey, cancellationToken);
        }

        var removed = await _store.DeleteAsync(info.Id, CancellationToken.None);
        return removed switch
        {
            BackupRemoved => Deleted(info),
            BackupStorageFailure failure => failure,
        };
    }

    private BackupDeletedResponse Deleted(BackupInfo info)
    {
        _bus.Publish(new BackupDeletedEvent(info.ProjectId, info.DatabaseName, info.Id, _timeProvider.GetUtcNow()));
        return new BackupDeletedResponse(info.Id);
    }

    [LoggerMessage(EventId = 7500, Level = LogLevel.Information, Message = "Backups initialized (backend: {Backend}, directory: {Directory})")]
    private static partial void LogInitialized(ILogger logger, string backend, string directory);

    [LoggerMessage(EventId = 7501, Level = LogLevel.Information, Message = "Backup {BackupId} of {DatabaseKey} completed ({CompressedBytes} compressed bytes)")]
    private static partial void LogCreated(ILogger logger, string backupId, string databaseKey, long compressedBytes);

    [LoggerMessage(EventId = 7502, Level = LogLevel.Warning, Message = "Recording backup {BackupId} failed: {Reason}")]
    private static partial void LogRecordFailed(ILogger logger, string backupId, string reason);

    private readonly record struct BackupTarget(
        string BackupId,
        string ProjectId,
        string DatabaseName,
        string DatabaseKey,
        string? DatabaseId,
        string? Label);
}

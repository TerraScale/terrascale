using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService : IDisposable
{
    public const int MaxLabelLength = 200;

    private const int PurgeListBatch = 1000;

    private readonly BackupConfig _config;
    private readonly BackupStore _store;
    private readonly BackupObjectStorage _storage;
    private readonly SqliteSnapshotCodec _codec;
    private readonly DocumentEngine _engine;
    private readonly PlatformEventBus _bus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackupService> _logger;
    private readonly TieredStorageService? _tiering;
    private readonly CleanupTracker _cleanup = new();
    private readonly Lock _subscriptionLock = new();
    private IDisposable? _subscription;
    private Func<string, string, long, CancellationToken, ValueTask<BackupApplyOutcome>> _restoreApplier;

    public BackupService(
        BackupConfig config,
        BackupStore store,
        BackupObjectStorage storage,
        SqliteSnapshotCodec codec,
        DocumentEngine engine,
        PlatformEventBus bus,
        TimeProvider timeProvider,
        ILogger<BackupService> logger,
        TieredStorageService? tiering = null)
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
        _restoreApplier = DefaultApplyAsync;
    }

    public BackupConfig Config => _config;

    public string StorageBackend => _storage.Backend;

    public void UseRestoreApplier(Func<string, string, long, CancellationToken, ValueTask<BackupApplyOutcome>> applier)
    {
        ArgumentNullException.ThrowIfNull(applier);
        Volatile.Write(ref _restoreApplier, applier);
    }

    public async ValueTask<BackupStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_config.WorkDirectory);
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

    public Task WhenCleanupIdleAsync() => _cleanup.WhenIdleAsync();

    public ValueTask<BackupListOutcome> ListBackupsAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        _store.ListAsync(projectId, databaseName, cancellationToken);

    public ValueTask<BackupLookupOutcome> GetBackupAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken) =>
        _store.GetAsync(projectId, databaseName, backupId, cancellationToken);

    public async ValueTask<BackupCreateOutcome> CreateBackupAsync(
        string projectId,
        string databaseName,
        string? label,
        CancellationToken cancellationToken)
    {
        var trimmedLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (trimmedLabel is { Length: > MaxLabelLength } || (trimmedLabel?.Any(char.IsControl) ?? false))
        {
            return new BackupInvalid($"Label must be at most {MaxLabelLength} printable characters.");
        }

        var databaseKey = SystemStore.ProjectDbKey(projectId, databaseName);
        var backupId = Ulid.NewUlid().ToString();
        Directory.CreateDirectory(_config.WorkDirectory);
        var rawPath = Path.Combine(_config.WorkDirectory, $"{backupId}.sqlite");
        var zstPath = Path.Combine(_config.WorkDirectory, $"{backupId}.sqlite.zst");
        try
        {
            var exported = await _engine.ExportSnapshotAsync(databaseKey, rawPath, cancellationToken);
            return exported switch
            {
                SnapshotExported snapshot when snapshot.SizeBytes > _config.MaxBytes =>
                    new BackupTooLarge($"Database snapshot is {snapshot.SizeBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}."),
                SnapshotExported snapshot => await CompressAndStoreAsync(
                    new BackupTarget(backupId, projectId, databaseName, databaseKey, trimmedLabel), snapshot, zstPath, cancellationToken),
                SnapshotNotFound => new BackupConflict("Database has no local data to back up (it is empty or cold)."),
                StorageFailure failure => new BackupStorageFailure($"Exporting the snapshot failed: {failure.Detail}"),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(rawPath);
            S3Streams.DeleteQuietly(zstPath);
        }
    }

    public async ValueTask<BackupDownloadOutcome> OpenBackupDownloadAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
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
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
            BackupInfo info => await DeleteFoundAsync(info, cancellationToken),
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
    }

    private async ValueTask<BackupCreateOutcome> CompressAndStoreAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        string zstPath,
        CancellationToken cancellationToken)
    {
        var compressed = await _codec.CompressFileAsync(snapshot.FilePath, zstPath, cancellationToken);
        return compressed switch
        {
            CompressedSnapshotInfo info when info.CompressedBytes > _config.MaxBytes =>
                new BackupTooLarge($"Compressed backup is {info.CompressedBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}."),
            CompressedSnapshotInfo info => await UploadAndRecordAsync(target, snapshot, info, cancellationToken),
            SnapshotCodecError error => new BackupStorageFailure($"Compressing the snapshot failed: {error.Reason}"),
        };
    }

    private async ValueTask<BackupCreateOutcome> UploadAndRecordAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        CompressedSnapshotInfo info,
        CancellationToken cancellationToken)
    {
        var objectKey = BackupObjectStorage.ObjectKey(target.ProjectId, target.DatabaseName, target.BackupId);
        var record = new BackupRecord(
            target.BackupId,
            target.ProjectId,
            target.DatabaseName,
            target.DatabaseKey,
            BackupStatus.Completed,
            _storage.Backend,
            objectKey,
            info.RawBytes,
            info.CompressedBytes,
            info.RawSha256,
            info.CompressedSha256,
            snapshot.LastSeq,
            snapshot.MaxHlc,
            _engine.NodeId,
            target.Label);
        var put = await _storage.Client.PutObjectAsync(objectKey, info.Path, BackupDownload.ContentType, null, cancellationToken);
        var uploadFailure = put switch
        {
            S3ObjectPut => await VerifyUploadAsync(objectKey, info.CompressedBytes, cancellationToken),
            S3Error error => $"Uploading {objectKey} failed: {error.Code} {error.Detail}",
        };
        if (uploadFailure is { } reason)
        {
            await RecordFailureAsync(record, cancellationToken);
            return new BackupStorageFailure(reason);
        }

        var inserted = await _store.InsertAsync(record, cancellationToken);
        return inserted switch
        {
            BackupInfo created => Completed(created),
            BackupStorageFailure failure => await DiscardObjectAsync(objectKey, failure, cancellationToken),
        };
    }

    private async ValueTask<string?> VerifyUploadAsync(string objectKey, long expectedBytes, CancellationToken cancellationToken)
    {
        var head = await _storage.Client.HeadObjectAsync(objectKey, cancellationToken);
        return head switch
        {
            S3ObjectMeta meta when meta.SizeBytes == expectedBytes => null,
            S3ObjectMeta meta => $"Uploaded {objectKey} is {meta.SizeBytes} bytes; expected {expectedBytes}.",
            S3NotFound => $"Uploaded {objectKey} is not visible in backup storage.",
            S3Error error => $"Verifying {objectKey} failed: {error.Code} {error.Detail}",
        };
    }

    private async ValueTask RecordFailureAsync(BackupRecord record, CancellationToken cancellationToken)
    {
        var failed = record with { Status = BackupStatus.Failed, RawSha256 = null, CompressedSha256 = null };
        var inserted = await _store.InsertAsync(failed, cancellationToken);
        var insertFailure = inserted switch
        {
            BackupInfo => null,
            BackupStorageFailure failure => failure.Message,
        };
        if (insertFailure is { } message)
        {
            LogRecordFailed(_logger, record.Id, message);
        }

        await _storage.Client.DeleteObjectAsync(record.ObjectKey, cancellationToken);
    }

    private async ValueTask<BackupCreateOutcome> DiscardObjectAsync(string objectKey, BackupStorageFailure failure, CancellationToken cancellationToken)
    {
        await _storage.Client.DeleteObjectAsync(objectKey, cancellationToken);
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
        var fetched = await FetchVerifiedAsync(info, cancellationToken);
        return fetched switch
        {
            FetchedBackup file => OpenTemporary(info, file),
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
    }

    private static BackupDownloadOutcome OpenTemporary(BackupInfo info, FetchedBackup file)
    {
        try
        {
            var stream = new FileStream(
                file.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                S3Streams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            return new BackupDownload(stream, file.SizeBytes, file.Sha256, $"{info.DatabaseName}-{info.Id}.sqlite.zst");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            S3Streams.DeleteQuietly(file.Path);
            return new BackupStorageFailure(ex.Message);
        }
    }

    private async ValueTask<FetchOutcome> FetchVerifiedAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_config.WorkDirectory);
        var path = Path.Combine(_config.WorkDirectory, $"{info.Id}.{Ulid.NewUlid()}.fetch.zst");
        var limit = Math.Min(_config.MaxBytes, info.CompressedBytes);
        var downloaded = await _storage.Client.GetObjectToFileAsync(info.ObjectKey, path, limit, cancellationToken);
        var outcome = downloaded switch
        {
            S3ObjectDownloaded file => await VerifyFetchedAsync(info, file, cancellationToken),
            S3NotFound => new BackupCorrupt($"Backup object '{info.ObjectKey}' is missing from storage."),
            S3Error { Code: S3Error.TooLargeCode } => new BackupCorrupt("Backup object is larger than its recorded size."),
            S3Error error => (FetchOutcome)new BackupStorageFailure($"Downloading the backup failed: {error.Code} {error.Detail}"),
        };
        var keep = outcome switch
        {
            FetchedBackup => true,
            BackupCorrupt => false,
            BackupStorageFailure => false,
        };
        if (!keep)
        {
            S3Streams.DeleteQuietly(path);
        }

        return outcome;
    }

    private static async ValueTask<FetchOutcome> VerifyFetchedAsync(BackupInfo info, S3ObjectDownloaded file, CancellationToken cancellationToken)
    {
        if (file.SizeBytes != info.CompressedBytes)
        {
            return new BackupCorrupt($"Backup object is {file.SizeBytes} bytes; expected {info.CompressedBytes}.");
        }

        var sha = file.Sha256.Length > 0 ? file.Sha256 : await S3Streams.HashFileAsync(file.FilePath, cancellationToken);
        return string.Equals(sha, info.CompressedSha256, StringComparison.OrdinalIgnoreCase)
            ? new FetchedBackup(file.FilePath, file.SizeBytes, sha)
            : new BackupCorrupt($"Backup SHA-256 {sha} does not match recorded {info.CompressedSha256}.");
    }

    private async ValueTask<BackupDeleteOutcome> DeleteFoundAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        var deleted = await _storage.Client.DeleteObjectAsync(info.ObjectKey, cancellationToken);
        var deleteFailure = deleted switch
        {
            S3Deleted => (BackupStorageFailure?)null,
            S3Error error => new BackupStorageFailure($"Deleting {info.ObjectKey} failed: {error.Code} {error.Detail}"),
        };
        if (deleteFailure is { } failed)
        {
            return failed;
        }

        var removed = await _store.DeleteAsync(info.Id, cancellationToken);
        return removed switch
        {
            BackupRemoved => new BackupDeletedResponse(info.Id),
            BackupStorageFailure failure => failure,
        };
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
        string? Label);

    private readonly record struct FetchedBackup(string Path, long SizeBytes, string Sha256);

    private readonly union FetchOutcome(FetchedBackup, BackupCorrupt, BackupStorageFailure);
}

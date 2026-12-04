using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed record TierEvictionPassResult(
    int Scanned,
    int Evicted,
    int Failed,
    long HotBytesBefore,
    long HotBytesAfter,
    IReadOnlyList<string> EvictedKeys);

public sealed partial class TieredStorageService
{
    private const string ProjectKeyPrefix = "p_";

    public static bool TryParseDatabaseKey(string databaseKey, out string projectId, out string databaseName)
    {
        projectId = string.Empty;
        databaseName = string.Empty;
        if (!databaseKey.StartsWith(ProjectKeyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = databaseKey[ProjectKeyPrefix.Length..];
        var separator = rest.IndexOf('_', StringComparison.Ordinal);
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }

        var parsedProject = rest[..separator];
        var parsedName = rest[(separator + 1)..];
        if (!Identifiers.IsValidDocumentId(parsedProject) || !Identifiers.IsValidName(parsedName))
        {
            return false;
        }

        projectId = parsedProject;
        databaseName = parsedName;
        return true;
    }

    public long LocalBytes(string databaseKey)
    {
        var path = LocalDatabasePath(databaseKey);
        return FileLength(path) + FileLength($"{path}-wal") + FileLength($"{path}-shm");
    }

    public ValueTask<TierEvictOutcome> EvictDatabaseNowAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        EvictKeyAsync(SystemStore.ProjectDbKey(projectId, databaseName), projectId, databaseName, cancellationToken);

    public async ValueTask<StorageStatusOutcome> GetStatusAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var databaseKey = SystemStore.ProjectDbKey(projectId, databaseName);
        var state = await _store.GetAsync(databaseKey, cancellationToken);
        var stateFailure = state switch
        {
            DatabaseStorageState => (TierStorageFailure?)null,
            TierStateMissing => null,
            TierStorageFailure failure => failure,
        };
        if (stateFailure is { } failedState)
        {
            return failedState;
        }

        var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
        var epochFailure = epoch switch
        {
            long => (TierStorageFailure?)null,
            TierStorageFailure failure => failure,
        };
        if (epochFailure is { } failedEpoch)
        {
            return failedEpoch;
        }

        var restoreEpoch = epoch switch
        {
            long value => value,
            TierStorageFailure => 0L,
        };
        var known = state switch
        {
            DatabaseStorageState found => found,
            TierStateMissing => null,
            TierStorageFailure => null,
        };
        if (!File.Exists(LocalDatabasePath(databaseKey)))
        {
            var tier = known is { Tier: StorageTier.Cold } ? StorageTier.Cold : StorageTier.Hot;
            return BuildStatus(databaseKey, projectId, databaseName, tier, 0, known?.LastSeq ?? 0, known?.MaxHlc ?? 0, known, restoreEpoch);
        }

        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary s => BuildStatus(
                databaseKey, projectId, databaseName, StorageTier.Hot, LocalBytes(databaseKey), s.LastSeq, s.MaxHlc, known, restoreEpoch),
            StorageFailure f => new TierStorageFailure(f.Detail),
        };
    }

    public async ValueTask<TierEvictionPassResult> RunEvictionPassAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierEvictionPassResult(0, 0, 0, 0, 0, []);
        }

        var candidates = new List<EvictionCandidate>();
        foreach (var hot in _engine.ListHotDatabases())
        {
            if (TryParseDatabaseKey(hot.DatabaseKey, out var projectId, out var databaseName))
            {
                candidates.Add(new EvictionCandidate(
                    hot.DatabaseKey,
                    projectId,
                    databaseName,
                    Math.Max(hot.DiskBytes, LocalBytes(hot.DatabaseKey)),
                    hot.LastAccessTimestamp));
            }
        }

        var hotBefore = candidates.Sum(static c => c.Bytes);
        var hotBytes = hotBefore;
        var evicted = new List<string>();
        var failed = 0;
        candidates.Sort(static (a, b) => a.LastAccessTimestamp.CompareTo(b.LastAccessTimestamp));
        foreach (var candidate in candidates)
        {
            var idle = _timeProvider.GetElapsedTime(candidate.LastAccessTimestamp) >= _config.IdleAfter;
            var overBudget = hotBytes > _config.HotMaxBytes;
            if (!idle && !overBudget)
            {
                continue;
            }

            var outcome = await EvictKeyAsync(candidate.DatabaseKey, candidate.ProjectId, candidate.DatabaseName, cancellationToken);
            var succeeded = outcome switch
            {
                EvictDatabaseResponse => true,
                TierNotFound => false,
                TierEvictConflict => false,
                TierInvalidDatabase => false,
                TierDisabled => false,
                TierStorageFailure => false,
            };
            if (succeeded)
            {
                evicted.Add(candidate.DatabaseKey);
                hotBytes -= candidate.Bytes;
                LogEvicted(_logger, candidate.DatabaseKey, idle ? "idle" : "hot-budget", candidate.Bytes);
            }
            else
            {
                failed++;
                LogEvictFailed(_logger, candidate.DatabaseKey, DescribeEvict(outcome));
            }
        }

        return new TierEvictionPassResult(candidates.Count, evicted.Count, failed, hotBefore, hotBytes, evicted);
    }

    public static string DescribeEvict(TierEvictOutcome outcome) => outcome switch
    {
        EvictDatabaseResponse response => $"evicted to {response.S3Key}",
        TierNotFound missing => missing.Message,
        TierEvictConflict conflict => conflict.Message,
        TierInvalidDatabase invalid => invalid.Message,
        TierDisabled disabled => disabled.Message,
        TierStorageFailure failure => failure.Message,
    };

    private async ValueTask<TierEvictOutcome> EvictKeyAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled; configure TS_S3_* and TS_TIERED_ENABLED.");
        }

        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return invalid;
        }

        if (Volatile.Read(ref _localEvictor) is { } customEvictor)
        {
            return await EvictWithCustomEvictorAsync(databaseKey, projectId, databaseName, customEvictor, cancellationToken);
        }

        var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
        var epochFailure = epoch switch
        {
            long => (TierStorageFailure?)null,
            TierStorageFailure failure => failure,
        };
        if (epochFailure is { } failedEpoch)
        {
            return failedEpoch;
        }

        var restoreEpoch = epoch switch
        {
            long value => value,
            TierStorageFailure => 0L,
        };
        EvictDatabaseResponse? response = null;
        TierEvictOutcome? uploadFailure = null;
        var evicted = await _engine.EvictDatabaseAsync(
            databaseKey,
            async (rawPath, meta, ct) =>
            {
                var uploaded = await UploadSnapshotForEvictionAsync(
                    databaseKey, projectId, databaseName, rawPath, meta.LastSeq, meta.MaxHlc, Math.Max(restoreEpoch, meta.RestoreEpoch), ct);
                var ok = uploaded switch
                {
                    EvictDatabaseResponse done => done,
                    TierNotFound => null,
                    TierEvictConflict => null,
                    TierInvalidDatabase => null,
                    TierDisabled => null,
                    TierStorageFailure => null,
                };
                if (ok is not null)
                {
                    response = ok;
                    return new EvictUploadVerified(ok.S3Key, ok.CompressedBytes);
                }

                uploadFailure = uploaded;
                return new StorageFailure(DescribeEvict(uploaded));
            },
            cancellationToken);

        return evicted switch
        {
            DatabaseEvicted when response is not null => FinishEviction(databaseKey, response),
            DatabaseEvicted => new TierStorageFailure("Eviction succeeded without recording snapshot metadata."),
            EvictBusy busy => new TierEvictConflict(databaseKey, $"Database has {busy.ActiveReaders} active reader(s); retry eviction."),
            EvictSkipped => await DescribeMissingLocalAsync(databaseKey, cancellationToken),
            StorageFailure failure => await RevertIfUploadedAsync(databaseKey, response is not null, uploadFailure ?? new TierStorageFailure(failure.Detail), cancellationToken),
        };
    }

    private async ValueTask<TierEvictOutcome> DescribeMissingLocalAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var cold = await _store.GetLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            TierColdLocal => new TierEvictConflict(databaseKey, "Database is already cold."),
            TierNotColdLocal => new TierNotFound(databaseKey, "Database has no local data to evict."),
            TierStorageFailure failure => failure,
        };
    }

    private readonly union RestoreEpochReadOutcome(long, TierStorageFailure);

    private async ValueTask<RestoreEpochReadOutcome> ReadRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var epoch = await _backups.GetRestoreEpochAsync(databaseKey, cancellationToken);
        return epoch switch
        {
            RestoreEpochInfo info => info.Epoch,
            BackupStorageFailure failure => new TierStorageFailure($"Reading the restore epoch failed: {failure.Message}"),
        };
    }

    private async ValueTask<TierEvictOutcome> RevertIfUploadedAsync(
        string databaseKey,
        bool markedCold,
        TierEvictOutcome reason,
        CancellationToken cancellationToken)
    {
        if (markedCold)
        {
            await MarkHotLoggedAsync(databaseKey, cancellationToken);
        }

        return reason;
    }

    private async ValueTask<TierEvictOutcome> EvictWithCustomEvictorAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>> evictor,
        CancellationToken cancellationToken)
    {
        if (!_gates.TryAcquire(databaseKey, out var lease))
        {
            return new TierEvictConflict(databaseKey, "Another tiering operation is in progress for this database.");
        }

        var rawPath = Path.Combine(WorkDirectory, $"{databaseKey}.{Ulid.NewUlid()}.evict.sqlite");
        try
        {
            if (!File.Exists(LocalDatabasePath(databaseKey)))
            {
                return await DescribeMissingLocalAsync(databaseKey, cancellationToken);
            }

            var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
            var epochFailure = epoch switch
            {
                long => (TierStorageFailure?)null,
                TierStorageFailure failure => failure,
            };
            if (epochFailure is { } failedEpoch)
            {
                return failedEpoch;
            }

            var restoreEpoch = epoch switch
            {
                long value => value,
                TierStorageFailure => 0L,
            };
            Directory.CreateDirectory(WorkDirectory);
            var exported = await _engine.ExportSnapshotAsync(databaseKey, rawPath, cancellationToken);
            return exported switch
            {
                SnapshotExported snapshot => await UploadAndDropLocalAsync(
                    databaseKey, projectId, databaseName, snapshot, Math.Max(restoreEpoch, snapshot.RestoreEpoch), evictor, cancellationToken),
                SnapshotNotFound => new TierNotFound(databaseKey, "Database has no local data to evict."),
                StorageFailure failure => new TierStorageFailure($"Exporting the snapshot failed: {failure.Detail}"),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(rawPath);
            lease.Dispose();
        }
    }

    private async ValueTask<TierEvictOutcome> UploadAndDropLocalAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        SnapshotExported snapshot,
        long restoreEpoch,
        Func<string, long, CancellationToken, ValueTask<LocalEvictOutcome>> evictor,
        CancellationToken cancellationToken)
    {
        var uploaded = await UploadSnapshotForEvictionAsync(
            databaseKey, projectId, databaseName, snapshot.FilePath, snapshot.LastSeq, snapshot.MaxHlc, restoreEpoch, cancellationToken);
        var response = uploaded switch
        {
            EvictDatabaseResponse done => done,
            TierNotFound => null,
            TierEvictConflict => null,
            TierInvalidDatabase => null,
            TierDisabled => null,
            TierStorageFailure => null,
        };
        if (response is null)
        {
            return uploaded;
        }

        var dropped = await evictor(databaseKey, snapshot.LastSeq, cancellationToken);
        return dropped switch
        {
            LocalDatabaseEvicted => FinishEviction(databaseKey, response),
            LocalDatabaseChanged changed => await RevertEvictionAsync(
                databaseKey,
                new TierEvictConflict(databaseKey, $"Database changed during eviction (seq {changed.ExpectedLastSeq} -> {changed.ActualLastSeq}); retry."),
                cancellationToken),
            TierStorageFailure failure => await RevertEvictionAsync(databaseKey, failure, cancellationToken),
        };
    }

    private EvictDatabaseResponse FinishEviction(string databaseKey, EvictDatabaseResponse response)
    {
        Volatile.Read(ref _evictedListener)?.Invoke(databaseKey);
        return response;
    }

    private async ValueTask<TierEvictOutcome> RevertEvictionAsync(string databaseKey, TierEvictOutcome reason, CancellationToken cancellationToken)
    {
        await MarkHotLoggedAsync(databaseKey, cancellationToken);
        return reason;
    }

    private DatabaseStorageStatus BuildStatus(
        string databaseKey,
        string projectId,
        string databaseName,
        string tier,
        long localBytes,
        long lastSeq,
        long maxHlc,
        DatabaseStorageState? known,
        long restoreEpoch) => new(
        databaseKey,
        projectId,
        databaseName,
        tier,
        IsEnabled,
        localBytes,
        lastSeq,
        maxHlc,
        known?.RawBytes ?? 0,
        known?.CompressedBytes ?? 0,
        known?.RawSha256,
        known?.S3Key,
        known?.LastEvictedAt,
        known?.LastEvictedNode,
        restoreEpoch);

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [LoggerMessage(EventId = 7410, Level = LogLevel.Information, Message = "Evicted {DatabaseKey} to cold storage ({Reason}, {Bytes} local bytes)")]
    private static partial void LogEvicted(ILogger logger, string databaseKey, string reason, long bytes);

    [LoggerMessage(EventId = 7411, Level = LogLevel.Warning, Message = "Eviction of {DatabaseKey} skipped: {Reason}")]
    private static partial void LogEvictFailed(ILogger logger, string databaseKey, string reason);

    private readonly record struct EvictionCandidate(
        string DatabaseKey,
        string ProjectId,
        string DatabaseName,
        long Bytes,
        long LastAccessTimestamp);
}

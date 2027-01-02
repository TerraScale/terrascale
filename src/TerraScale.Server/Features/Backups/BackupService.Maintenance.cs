using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public readonly record struct ScheduledBackupTarget(string ProjectId, string DatabaseName, IReadOnlyList<string> Regions, string? Trace = null);

public enum BackupTurn
{
    Skip,
    Now,
    AfterOthers,
}

public readonly record struct BackupScheduleResult(int Created, int Skipped, int Failed, int Pruned)
{
    public bool UploadsRefused { get; init; }
}

public sealed partial class BackupService
{
    private const int ScheduleScanPage = 500;

    private static readonly string[] StaleWorkSuffixes =
    [
        ".tmp",
        ".fetch.zst",
        ".restore.sqlite",
        ".materialize.sqlite",
        ".sqlite",
        ".sqlite.zst",
        ".delta.zst",
        ".idx.zst",
        ".tiering-tmp",
    ];

    public async ValueTask<BackupScheduleResult> RunScheduledBackupsAsync(
        Func<ScheduledBackupTarget, BackupTurn> chooseTurn,
        Func<ScheduledBackupTarget, CancellationToken, ValueTask<ScheduledBackupTarget?>> prepare,
        CancellationToken cancellationToken)
    {
        var created = 0;
        var skipped = 0;
        var failed = 0;
        var pruned = 0;
        var uploadsRefused = false;
        var now = _timeProvider.GetUtcNow();
        var freshness = _config.ScheduleInterval * 0.9;
        await foreach (var target in OrderTargetsAsync(chooseTurn, prepare, () => skipped++, () => failed++, cancellationToken))
        {
            BackupInfo? latest = null;
            var targetFailed = false;
            await foreach (var item in EnumerateBackupsAsync(target.ProjectId, target.DatabaseName, Failed, cancellationToken))
            {
                if (item.Status == BackupStatus.Completed)
                {
                    latest = item;
                    break;
                }
            }

            if (targetFailed)
            {
                continue;
            }

            if (latest is not null && (now - latest.CreatedAt < freshness
                || await IsUnchangedColdBackupAsync(latest, now, cancellationToken)))
            {
                skipped++;
            }
            else
            {
                if (created > 0 && _config.SchedulePaceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_config.SchedulePaceDelay, _timeProvider, cancellationToken);
                }

                var outcome = await CreateBackupInternalAsync(target.ProjectId, target.DatabaseName, "scheduled", allowReservedLabel: true, cancellationToken);
                var completed = outcome switch
                {
                    BackupInfo made => await SavedAsync(made),
                    BackupConflict { EmptyDatabase: true } => await FindTraceOfDataAsync(target, latest, cancellationToken) switch
                    {
                        DataTrace trace => DataMissing(trace.Detail),
                        UseUnrecorded => UseUnknown(),
                        NeverUsed => Skipped(),
                    },
                    BackupConflict conflict => CreationFailed(conflict.Message),
                    BackupInvalid invalid => CreationFailed(invalid.Message),
                    BackupTooLarge tooLarge => CreationFailed(tooLarge.Message),
                    BackupUploadRefused => UploadsHeld(),
                    BackupStorageFailure storage => CreationFailed(storage.Message),
                };
                if (uploadsRefused)
                {
                    break;
                }

                if (!completed)
                {
                    continue;
                }

                created++;
            }

            pruned += await ApplyRetentionAsync(target, Failed, cancellationToken);

            async ValueTask<bool> SavedAsync(BackupInfo made)
            {
                if (made.LastSeq > 0 && _system is not null)
                {
                    await _system.RecordUseAsync(target.ProjectId, target.DatabaseName, cancellationToken);
                }

                return true;
            }

            bool Skipped()
            {
                skipped++;
                return false;
            }

            bool UseUnknown()
            {
                if (now.DayOfWeek == DayOfWeek.Monday || _config.ScheduleInterval >= TimeSpan.FromDays(7))
                {
                    LogUseUnknown(_logger, target.ProjectId, target.DatabaseName);
                }

                return Skipped();
            }

            bool DataMissing(string trace)
            {
                failed++;
                LogDataMissing(_logger, target.ProjectId, target.DatabaseName, trace);
                return false;
            }

            bool UploadsHeld()
            {
                uploadsRefused = true;
                return false;
            }

            bool CreationFailed(string reason)
            {
                Failed(reason);
                return false;
            }

            void Failed(string reason)
            {
                targetFailed = true;
                failed++;
                LogScheduledFailed(_logger, target.ProjectId, target.DatabaseName, reason);
            }
        }

        LogScheduleCompleted(_logger, created, skipped, failed, pruned);
        return new BackupScheduleResult(created, skipped, failed, pruned) { UploadsRefused = uploadsRefused };
    }

    private readonly record struct DataTrace(string Detail);

    private readonly record struct UseUnrecorded;

    private readonly record struct NeverUsed;

    private readonly union DataTraceOutcome(DataTrace, UseUnrecorded, NeverUsed);

    private async ValueTask<DataTraceOutcome> FindTraceOfDataAsync(ScheduledBackupTarget target, BackupInfo? latest, CancellationToken cancellationToken)
    {
        if (_system is null)
        {
            return new DataTrace("its record cannot be read on this server");
        }

        var lookup = await _system.GetDatabaseByNameAsync(target.ProjectId, target.DatabaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo found when await DatabaseTraces.FindAsync(found, latest, _store, _tiering, cancellationToken) is { } trace => new DataTrace(trace),
            DatabaseInfo when target.Trace is { } trace => await RememberUseAsync(target, trace, cancellationToken),
            DatabaseInfo found when DatabaseTraces.SaysNeverUsed(found) => new NeverUsed(),
            DatabaseInfo { Tenant.Template: null or "" } => new UseUnrecorded(),
            DatabaseInfo => new DataTrace("its record does not show that it was never used"),
            SystemNotFound => new NeverUsed(),
            SystemStorageError failure => new DataTrace($"its record cannot be read: {failure.Message}"),
        };
    }

    private async ValueTask<DataTraceOutcome> RememberUseAsync(ScheduledBackupTarget target, string trace, CancellationToken cancellationToken)
    {
        if (_system is not null)
        {
            await _system.RecordUseAsync(target.ProjectId, target.DatabaseName, cancellationToken);
        }

        return new DataTrace(trace);
    }

    private async ValueTask<bool> IsUnchangedColdBackupAsync(BackupInfo latest, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_tiering is not { IsEnabled: true } || latest.Label != "scheduled"
            || latest.StorageBackend != _storage.Backend || latest.CreatedByNode != _tiering.NodeId
            || latest.RawSha256 is not { Length: 64 } hash || latest.CompressedBytes <= 0
            || (_config.RetentionDays > 0 && now - latest.CreatedAt >= TimeSpan.FromDays(_config.RetentionDays))
            || _engine.DatabaseExists(latest.DatabaseKey))
        {
            return false;
        }

        var cold = await _tiering.GetStateAsync(latest.DatabaseKey, cancellationToken) switch
        {
            DatabaseStorageState { Tier: StorageTier.Cold, Legacy: false } found => found,
            DatabaseStorageState => null,
            TierStateMissing => null,
            TierStorageFailure => null,
        };
        if (cold is null
            || cold.NodeId != _tiering.NodeId
            || cold.S3Key is not { Length: > 0 }
            || cold.RawBytes <= 0
            || cold.RawSha256 is not { Length: 64 }
            || cold.LastSeq != latest.LastSeq
            || cold.MaxHlc != latest.MaxHlc)
        {
            return false;
        }

        var sameVersion = (cold.LastSeq > 0 && cold.MaxHlc > 0)
            || (cold.RawSha256 == hash && cold.RawBytes == latest.RawBytes);
        if (!sameVersion)
        {
            return false;
        }

        var epochMatches = await _store.GetRestoreEpochAsync(latest.DatabaseKey, cancellationToken) switch
        {
            RestoreEpochInfo epoch => epoch.Epoch == cold.RestoreEpoch
                && (epoch.RestoredAt is null || epoch.RestoredAt <= latest.CreatedAt),
            BackupStorageFailure => false,
        };
        if (!epochMatches)
        {
            return false;
        }

        return await FindAvailableChainAsync(latest, cancellationToken) is not null && !_engine.DatabaseExists(latest.DatabaseKey);
    }

    public async ValueTask<int> ReconcileRestoreEpochsAsync(Action<string> requestCatchUp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestCatchUp);
        var reconciled = 0;
        var idle = new IdleTurns(_timeProvider);
        foreach (var (databaseKey, _) in _engine.EnumerateDatabaseFiles())
        {
            if (PlatformStorage.IsPlatformEngineKey(databaseKey) || !Identifiers.IsValidDocumentId(databaseKey))
            {
                continue;
            }

            await idle.WaitAsync(cancellationToken);
            var local = await _engine.ReadHeldRestoreEpochAsync(databaseKey, cancellationToken) switch
            {
                long epoch => epoch,
                StorageFailure => -1L,
            };
            if (local < 0)
            {
                continue;
            }

            var authoritative = await _store.GetRestoreEpochAsync(databaseKey, cancellationToken);
            switch (authoritative)
            {
                case RestoreEpochInfo info when local < info.Epoch:
                    requestCatchUp(databaseKey);
                    reconciled++;
                    break;
                case RestoreEpochInfo info when local > info.Epoch:
                    if (await RaiseOwnEpochAsync(databaseKey, local, cancellationToken))
                    {
                        reconciled++;
                    }

                    break;
                case RestoreEpochInfo:
                    break;
                case BackupStorageFailure failure:
                    LogReconcileFailed(_logger, databaseKey, failure.Message);
                    break;
            }
        }

        if (reconciled > 0)
        {
            LogReconciled(_logger, reconciled);
        }

        return reconciled;
    }

    private async ValueTask<bool> RaiseOwnEpochAsync(string databaseKey, long local, CancellationToken cancellationToken)
    {
        var origin = await _engine.GetRestoreOriginNodeAsync(databaseKey, cancellationToken);
        var own = origin switch
        {
            RestoreOriginNode { NodeId: var node } => string.Equals(node, _engine.NodeId, StringComparison.Ordinal),
            RestoreOriginUnknown => false,
            StorageFailure failure => ReconcileFailed(databaseKey, failure.Detail),
        };
        if (!own || origin is not RestoreOriginNode { RestoredHlc: var restoredHlc } || await _store.IsOlderThanDeletionAsync(databaseKey, restoredHlc, cancellationToken))
        {
            return false;
        }

        var raised = await _store.RaiseEpochAsync(databaseKey, local, _engine.NodeId, restoredHlc > 0 ? restoredHlc : _engine.Clock.Current(), _timeProvider, cancellationToken);
        return raised switch
        {
            RestoreEpochInfo => true,
            BackupStorageFailure raiseFailure => ReconcileFailed(databaseKey, raiseFailure.Message),
        };
    }

    private bool ReconcileFailed(string databaseKey, string reason)
    {
        LogReconcileFailed(_logger, databaseKey, reason);
        return false;
    }

    private readonly union CompletedCountOutcome(long, BackupStorageFailure);

    private async ValueTask<CompletedCountOutcome> CountCompletedAsync(
        string projectId, string databaseName, bool manualOnly, CancellationToken cancellationToken)
    {
        List<FilterNode> clauses =
        [
            new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
            new FilterNode(FilterOperator.Eq, "database_name", SystemDocuments.ToElement(databaseName)),
            new FilterNode(FilterOperator.Eq, "status", SystemDocuments.ToElement(BackupStatus.Completed)),
        ];
        if (manualOnly)
        {
            clauses.Add(new FilterNode(FilterOperator.Neq, "label", SystemDocuments.ToElement("scheduled")));
        }

        var queried = await _engine.CountDocumentsAsync(
            SystemStore.SystemDb,
            BackupStore.BackupsCollection,
            new FilterNode(FilterOperator.And, Children: clauses),
            cancellationToken);
        return queried switch
        {
            long total => total,
            CollectionNotFound => 0L,
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private async ValueTask<int> ApplyRetentionAsync(ScheduledBackupTarget target, Action<string> onFailure, CancellationToken cancellationToken)
    {
        var counted = await CountCompletedAsync(target.ProjectId, target.DatabaseName, manualOnly: true, cancellationToken);
        return counted switch
        {
            long manualCompleted => await PruneExpiredAsync(target, manualCompleted, onFailure, cancellationToken),
            BackupStorageFailure failure => PruneFailed(failure, onFailure),
        };
    }

    private static int PruneFailed(BackupStorageFailure failure, Action<string> onFailure)
    {
        onFailure(failure.Message);
        return 0;
    }

    private async ValueTask<int> PruneExpiredAsync(
        ScheduledBackupTarget target, long manualCompleted, Action<string> onFailure, CancellationToken cancellationToken)
    {
        var cutoff = _config.RetentionDays > 0 ? _timeProvider.GetUtcNow() - TimeSpan.FromDays(_config.RetentionDays) : DateTimeOffset.MinValue;
        var keep = Math.Max(1, Math.Min(_config.RetentionCount, _config.MaxPerDatabase - manualCompleted));
        var completedRank = 0;
        var toPrune = new List<string>();
        await foreach (var backup in EnumerateBackupsAsync(target.ProjectId, target.DatabaseName, onFailure, cancellationToken))
        {
            if (backup.Status == BackupStatus.Completed)
            {
                if (backup.Label != "scheduled")
                {
                    continue;
                }

                completedRank++;
                if (completedRank == 1 || (completedRank <= keep && backup.CreatedAt >= cutoff))
                {
                    continue;
                }
            }
            else if (backup.Status != BackupStatus.Failed)
            {
                continue;
            }

            toPrune.Add(backup.Id);
        }

        var pruned = 0;
        for (var i = 0; i < toPrune.Count; i++)
        {
            var deleted = await DeleteBackupAsync(target.ProjectId, target.DatabaseName, toPrune[i], cancellationToken);
            pruned += deleted switch
            {
                BackupDeletedResponse => 1,
                BackupNotFound => 0,
                BackupStorageFailure failure => PruneFailed(failure, onFailure),
            };
        }

        return pruned;
    }

    private async IAsyncEnumerable<BackupInfo> EnumerateBackupsAsync(
        string projectId,
        string databaseName,
        Action<string> onFailure,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var outcome = await _store.ListPageAsync(projectId, databaseName, cursor, cancellationToken);
            var page = outcome switch
            {
                BackupStore.BackupPage found => found,
                BackupStorageFailure failure => Failed(failure),
            };
            if (page is null)
            {
                yield break;
            }

            foreach (var item in page.Items)
            {
                yield return item;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        BackupStore.BackupPage? Failed(BackupStorageFailure failure)
        {
            onFailure(failure.Message);
            return null;
        }
    }

    private async IAsyncEnumerable<ScheduledBackupTarget> OrderTargetsAsync(
        Func<ScheduledBackupTarget, BackupTurn> chooseTurn,
        Func<ScheduledBackupTarget, CancellationToken, ValueTask<ScheduledBackupTarget?>> prepare,
        Action onSkipped,
        Action onScanFailure,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var afterOthers = new List<ScheduledBackupTarget>();
        await foreach (var target in EnumerateScheduleTargetsAsync(onScanFailure, cancellationToken))
        {
            switch (chooseTurn(target))
            {
                case BackupTurn.Now:
                    yield return target;
                    break;
                case BackupTurn.AfterOthers:
                    afterOthers.Add(target);
                    break;
                case BackupTurn.Skip:
                    onSkipped();
                    break;
            }
        }

        foreach (var target in afterOthers)
        {
            if (await prepare(target, cancellationToken) is { } prepared)
            {
                yield return prepared;
            }
            else
            {
                onSkipped();
            }
        }
    }

    private async IAsyncEnumerable<ScheduledBackupTarget> EnumerateScheduleTargetsAsync(
        Action onScanFailure,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var page = await _engine.QueryAsync(
                SystemStore.SystemDb,
                "databases",
                new QueryRequest(Limit: ScheduleScanPage, Cursor: cursor, IncludeTotal: false),
                cancellationToken);
            var response = page switch
            {
                QueryResponse found => found,
                CollectionNotFound => null,
                EngineValidationFailure => ScanFailed(),
                StorageFailure => ScanFailed(),
            };
            if (response is null)
            {
                yield break;
            }

            foreach (var document in response.Items)
            {
                if (SystemDocuments.ReadString(document, "project_id") is { Length: > 0 } projectId
                    && SystemDocuments.ReadString(document, "name") is { Length: > 0 } name
                    && !PlatformIdentity.IsProtectedDatabase(projectId, name))
                {
                    if (SystemStore.ToDatabaseInfo(document).Fork?.PreviewOwner is not null)
                    {
                        continue;
                    }

                    if (!name.StartsWith("fork_", StringComparison.Ordinal)
                        || _system is not null && await _system.GetDatabaseByNameAsync(projectId, name, cancellationToken) is DatabaseInfo db && db.Fork?.PreviewOwner is null && DatabaseReadiness.IsReady(db))
                    {
                        yield return new ScheduledBackupTarget(projectId, name, ReadTargetRegions(document));
                    }
                }
            }

            cursor = response.NextCursor;
        }
        while (cursor is not null);

        QueryResponse? ScanFailed()
        {
            onScanFailure();
            return null;
        }
    }

    private static IReadOnlyList<string> ReadTargetRegions(StoredDocument document)
    {
        if (!document.Data.TryGetValue("regions", out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && DatabaseRegions.NormalizeRegion(item.GetString()) is { } normalized)
            {
                set.Add(normalized);
            }
        }

        return set.Count == 0 ? [] : [.. set];
    }

    private void SweepWorkDirectory()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_config.WorkDirectory))
            {
                var name = Path.GetFileName(file);
                if (StaleWorkSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal)))
                {
                    StorageStreams.DeleteQuietly(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSweepFailed(_logger, _config.WorkDirectory, ex.Message);
        }
    }

    private void SweepRestoreStagingFiles()
    {
        var dbsDir = Path.GetDirectoryName(_engine.ResolveDatabasePath(SystemStore.SystemDb));
        if (string.IsNullOrEmpty(dbsDir) || !Directory.Exists(dbsDir))
        {
            return;
        }

        SweepRestoreFilesIn(dbsDir);
        try
        {
            foreach (var level1 in Directory.EnumerateDirectories(dbsDir))
            {
                if (!IsHexShardDirectory(level1))
                {
                    continue;
                }

                foreach (var level2 in Directory.EnumerateDirectories(level1))
                {
                    if (!IsHexShardDirectory(level2))
                    {
                        continue;
                    }

                    SweepRestoreFilesIn(level2);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSweepFailed(_logger, dbsDir, ex.Message);
        }
    }

    private void SweepRestoreFilesIn(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.restore.sqlite*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".restore.sqlite", StringComparison.Ordinal)
                    || name.EndsWith(".restore.sqlite-wal", StringComparison.Ordinal)
                    || name.EndsWith(".restore.sqlite-shm", StringComparison.Ordinal)
                    || (name.Contains(".restore.sqlite.", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal)))
                {
                    StorageStreams.DeleteQuietly(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSweepFailed(_logger, directory, ex.Message);
        }
    }

    private static bool IsHexShardDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == 2 && char.IsAsciiHexDigitLower(name[0]) && char.IsAsciiHexDigitLower(name[1]);
    }

    [LoggerMessage(EventId = 7520, Level = LogLevel.Information, Message = "Scheduled backups finished: {Created} created, {Skipped} skipped, {Failed} failed, {Pruned} pruned")]
    private static partial void LogScheduleCompleted(ILogger logger, int created, int skipped, int failed, int pruned);

    [LoggerMessage(EventId = 7521, Level = LogLevel.Warning, Message = "Scheduled backup of {ProjectId}/{DatabaseName} failed: {Reason}")]
    private static partial void LogScheduledFailed(ILogger logger, string projectId, string databaseName, string reason);

    [LoggerMessage(EventId = 7532, Level = LogLevel.Error, Message = "Data missing: no server has a copy of {ProjectId}/{DatabaseName}, so it cannot be backed up, and it is not known to be empty: {Trace}")]
    private static partial void LogDataMissing(ILogger logger, string projectId, string databaseName, string trace);

    [LoggerMessage(EventId = 7533, Level = LogLevel.Information, Message = "No server has a copy of {ProjectId}/{DatabaseName}: it was reserved before use was recorded and nothing shows that it ever had data, so it was most likely never used; this is said once a week")]
    private static partial void LogUseUnknown(ILogger logger, string projectId, string databaseName);

    [LoggerMessage(EventId = 7522, Level = LogLevel.Information, Message = "Reconciled {Count} restore epoch(s) at startup")]
    private static partial void LogReconciled(ILogger logger, int count);

    [LoggerMessage(EventId = 7523, Level = LogLevel.Warning, Message = "Reconciling the restore epoch of {DatabaseKey} failed: {Reason}")]
    private static partial void LogReconcileFailed(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7524, Level = LogLevel.Warning, Message = "Sweeping stale backup work files in {Directory} failed: {Reason}")]
    private static partial void LogSweepFailed(ILogger logger, string directory, string reason);
}

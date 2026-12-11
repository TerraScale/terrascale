using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public readonly record struct ScheduledBackupTarget(string ProjectId, string DatabaseName, IReadOnlyList<string> Regions);

public readonly record struct BackupScheduleResult(int Created, int Skipped, int Failed, int Pruned);

public sealed partial class BackupService
{
    private const int ScheduleScanPage = 500;

    private const int MaxScheduleTargets = 100_000;

    private static readonly string[] StaleWorkSuffixes = [".tmp", ".fetch.zst", ".restore.sqlite", ".sqlite", ".sqlite.zst", ".tiering-tmp"];

    public ValueTask<BackupScheduleResult> RunScheduledBackupsAsync(Func<string, bool>? isCaughtUp, CancellationToken cancellationToken) =>
        RunScheduledBackupsAsync(
            isCaughtUp is null
                ? null
                : target => isCaughtUp(SystemStore.ProjectDbKey(target.ProjectId, target.DatabaseName)),
            cancellationToken);

    public async ValueTask<BackupScheduleResult> RunScheduledBackupsAsync(Func<ScheduledBackupTarget, bool>? shouldRunTarget, CancellationToken cancellationToken)
    {
        var created = 0;
        var skipped = 0;
        var failed = 0;
        var pruned = 0;
        var now = _timeProvider.GetUtcNow();
        var freshness = _config.ScheduleInterval * 0.9;
        await foreach (var target in EnumerateScheduleTargetsAsync(() => failed++, cancellationToken))
        {
            if (shouldRunTarget is not null && !shouldRunTarget(target))
            {
                skipped++;
                continue;
            }

            if (created > 0 && _config.SchedulePaceDelay > TimeSpan.Zero)
            {
                await Task.Delay(_config.SchedulePaceDelay, _timeProvider, cancellationToken);
            }

            var listed = await _store.ListAsync(target.ProjectId, target.DatabaseName, cancellationToken);
            if (listed is not BackupListResponse existing)
            {
                failed++;
                continue;
            }

            var latest = existing.Items.Where(static b => b.Status == BackupStatus.Completed).Select(static b => b.CreatedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            if (now - latest < freshness)
            {
                pruned += await ApplyRetentionAsync(existing.Items, cancellationToken);
                skipped++;
                continue;
            }

            if (existing.Items.Count(static item => item.Status == BackupStatus.Completed && item.Label != "scheduled") >= _config.MaxPerDatabase)
            {
                failed++;
                continue;
            }

            var outcome = await CreateBackupInternalAsync(target.ProjectId, target.DatabaseName, "scheduled", allowReservedLabel: true, cancellationToken);
            switch (outcome)
            {
                case BackupInfo:
                    created++;
                    if (await _store.ListAsync(target.ProjectId, target.DatabaseName, cancellationToken) is BackupListResponse updated)
                    {
                        pruned += await ApplyRetentionAsync(updated.Items, cancellationToken);
                    }
                    else
                    {
                        failed++;
                    }
                    break;
                case BackupConflict { EmptyDatabase: true }:
                    skipped++;
                    break;
                case BackupConflict conflict:
                    failed++;
                    LogScheduledFailed(_logger, target.ProjectId, target.DatabaseName, conflict.Message);
                    break;
                case BackupInvalid invalid:
                    failed++;
                    LogScheduledFailed(_logger, target.ProjectId, target.DatabaseName, invalid.Message);
                    break;
                case BackupTooLarge tooLarge:
                    failed++;
                    LogScheduledFailed(_logger, target.ProjectId, target.DatabaseName, tooLarge.Message);
                    break;
                case BackupStorageFailure storage:
                    failed++;
                    LogScheduledFailed(_logger, target.ProjectId, target.DatabaseName, storage.Message);
                    break;
            }
        }

        LogScheduleCompleted(_logger, created, skipped, failed, pruned);
        return new BackupScheduleResult(created, skipped, failed, pruned);
    }

    public async ValueTask<int> ReconcileRestoreEpochsAsync(Action<string> requestCatchUp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestCatchUp);
        var reconciled = 0;
        foreach (var (databaseKey, _) in _engine.EnumerateDatabaseFiles())
        {
            if (string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal) || !Identifiers.IsValidDocumentId(databaseKey))
            {
                continue;
            }

            var local = await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken) switch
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
        if (!own)
        {
            return false;
        }

        var raised = await _store.RaiseEpochAsync(databaseKey, local, _engine.NodeId, _engine.Clock.Current(), _timeProvider, cancellationToken);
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

    private async ValueTask<BackupCreateOutcome?> CheckPerDatabaseCapAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "database_name", SystemDocuments.ToElement(databaseName)),
                new FilterNode(FilterOperator.Eq, "status", SystemDocuments.ToElement(BackupStatus.Completed)),
            ]);
        var queried = await _engine.QueryAsync(
            SystemStore.SystemDb,
            BackupStore.BackupsCollection,
            new QueryRequest(Where: filter, Limit: 1, IncludeTotal: true),
            cancellationToken);
        return queried switch
        {
            QueryResponse response when response.Total >= _config.MaxPerDatabase =>
                new BackupConflict($"Database already has {_config.MaxPerDatabase} backups (TS_BACKUPS_MAX_PER_DB); delete an older backup first."),
            QueryResponse => null,
            CollectionNotFound => null,
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private async ValueTask<int> ApplyRetentionAsync(IReadOnlyList<BackupInfo> items, CancellationToken cancellationToken)
    {
        var cutoff = _config.RetentionDays > 0 ? _timeProvider.GetUtcNow() - TimeSpan.FromDays(_config.RetentionDays) : DateTimeOffset.MinValue;
        var manualCompleted = items.Count(static b => b.Status == BackupStatus.Completed && !string.Equals(b.Label, "scheduled", StringComparison.Ordinal));
        var slotAllowance = Math.Max(0, _config.MaxPerDatabase - manualCompleted);
        var keep = Math.Min(_config.RetentionCount, slotAllowance);
        var scheduled = items
            .Where(static b => string.Equals(b.Label, "scheduled", StringComparison.Ordinal) || b.Status == BackupStatus.Failed)
            .OrderByDescending(static b => b.CreatedAt)
            .ToList();
        var pruned = 0;
        var completedRank = 0;
        foreach (var backup in scheduled)
        {
            var completed = backup.Status == BackupStatus.Completed;
            var expired = backup.Status == BackupStatus.Failed
                || (completed && completedRank > 0 && (completedRank >= keep || backup.CreatedAt < cutoff));
            if (completed)
            {
                completedRank++;
            }

            if (!expired)
            {
                continue;
            }

            var deleted = await DeleteFoundAsync(backup, cancellationToken);
            pruned += deleted switch
            {
                BackupDeletedResponse => 1,
                BackupNotFound => 0,
                BackupStorageFailure => 0,
            };
        }

        return pruned;
    }

    private async IAsyncEnumerable<ScheduledBackupTarget> EnumerateScheduleTargetsAsync(
        Action onScanFailure,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < MaxScheduleTargets; offset += ScheduleScanPage)
        {
            var page = await _engine.QueryAsync(
                SystemStore.SystemDb,
                "databases",
                new QueryRequest(Limit: ScheduleScanPage, Offset: offset),
                cancellationToken);
            if (page is CollectionNotFound)
            {
                yield break;
            }

            if (page is not QueryResponse response)
            {
                onScanFailure();
                yield break;
            }

            foreach (var document in response.Items)
            {
                if (SystemDocuments.ReadString(document, "project_id") is { Length: > 0 } projectId
                    && SystemDocuments.ReadString(document, "name") is { Length: > 0 } name
                    && !PlatformIdentity.IsSystemDatabase(projectId, name))
                {
                    yield return new ScheduledBackupTarget(projectId, name, ReadTargetRegions(document));
                }
            }

            if (response.Items.Count < ScheduleScanPage)
            {
                yield break;
            }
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

    [LoggerMessage(EventId = 7520, Level = LogLevel.Information, Message = "Scheduled backups finished: {Created} created, {Skipped} skipped, {Failed} failed, {Pruned} pruned")]
    private static partial void LogScheduleCompleted(ILogger logger, int created, int skipped, int failed, int pruned);

    [LoggerMessage(EventId = 7521, Level = LogLevel.Warning, Message = "Scheduled backup of {ProjectId}/{DatabaseName} failed: {Reason}")]
    private static partial void LogScheduledFailed(ILogger logger, string projectId, string databaseName, string reason);

    [LoggerMessage(EventId = 7522, Level = LogLevel.Information, Message = "Reconciled {Count} restore epoch(s) at startup")]
    private static partial void LogReconciled(ILogger logger, int count);

    [LoggerMessage(EventId = 7523, Level = LogLevel.Warning, Message = "Reconciling the restore epoch of {DatabaseKey} failed: {Reason}")]
    private static partial void LogReconcileFailed(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7524, Level = LogLevel.Warning, Message = "Sweeping stale backup work files in {Directory} failed: {Reason}")]
    private static partial void LogSweepFailed(ILogger logger, string directory, string reason);
}

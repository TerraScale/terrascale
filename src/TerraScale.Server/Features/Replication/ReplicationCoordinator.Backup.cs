using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BackupCopyReady(string DatabaseKey);

public readonly record struct BackupCopyNowhere(string DatabaseKey, string? Trace);

public readonly record struct BackupCopyUnsettled(string DatabaseKey, string Reason);

public readonly union BackupCopyOutcome(BackupCopyReady, BackupCopyNowhere, BackupCopyUnsettled);

public sealed partial class ReplicationCoordinator
{
    private const string NotCaughtUp = "this server has not caught up on it from its peers";

    public bool HasReadyBackupCopy(string databaseKey) =>
        HasBackupSource(databaseKey) && CheckReadGate(databaseKey) is GateOpen;

    public async ValueTask<BackupCopyOutcome> PrepareBackupCopyAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var outcome = await FindBackupCopyAsync(databaseKey, cancellationToken);
        if (outcome is BackupCopyUnsettled unsettled)
        {
            Interlocked.Increment(ref _backupsSkipped);
            LogBackupSkipped(_logger, databaseKey, unsettled.Reason);
        }

        return outcome;
    }

    private async ValueTask<BackupCopyOutcome> FindBackupCopyAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _startupFailure) is not null || !CatalogCurrent)
        {
            return new BackupCopyUnsettled(databaseKey, "this server has not caught up on the list of databases");
        }

        if (HasBackupSource(databaseKey))
        {
            return HasReadyBackupCopy(databaseKey)
                ? new BackupCopyReady(databaseKey)
                : await CatchUpForBackupAsync(databaseKey, NotCaughtUp, cancellationToken);
        }

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => await FindElsewhereAsync(record, cancellationToken),
            DatabaseUnrecorded => new BackupCopyUnsettled(databaseKey, "its record disappeared while the backup was prepared"),
            StorageFailure failure => new BackupCopyUnsettled(databaseKey, $"its record cannot be read: {failure.Detail}"),
        };
    }

    private async ValueTask<BackupCopyOutcome> FindElsewhereAsync(DatabaseRecorded record, CancellationToken cancellationToken)
    {
        var databaseKey = record.DatabaseKey;
        var startedAt = _index.Changes;
        if (_engine.DatabaseExists(databaseKey))
        {
            return await CatchUpForBackupAsync(databaseKey, "the copy on this server is not complete", cancellationToken);
        }

        var cold = await CheckLocalColdAsync(databaseKey, cancellationToken);
        if (cold is StorageFailure failure)
        {
            return new BackupCopyUnsettled(databaseKey, $"its storage tier cannot be read: {failure.Detail}");
        }

        if (cold is LocalColdDatabase)
        {
            return await CatchUpForBackupAsync(databaseKey, "its copy in object storage is not ready", cancellationToken);
        }

        var peers = FilterPeersForRegions(_discovery.GetPeers(), record.Regions);
        var answers = await Task.WhenAll(peers.Select(peer => AskHoldsDataAsync(peer, databaseKey, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();
        var holders = answers.Where(static answer => answer is PeerHolds).Select(NodeOf).ToArray();
        if (holders.Length > 0)
        {
            _index.Remove(databaseKey, startedAt);
            return await CatchUpForBackupAsync(databaseKey, $"it could not be copied from {string.Join(", ", holders)}", cancellationToken);
        }

        var silent = answers.Where(static answer => answer is PeerCannotTell).Select(NodeOf).ToArray();
        return silent.Length > 0
            ? new BackupCopyUnsettled(databaseKey, $"no reachable server has a copy, and {string.Join(", ", silent)} cannot be asked")
            : new BackupCopyNowhere(databaseKey, TraceOf(databaseKey, answers));
    }

    private async Task<PeerHoldAnswer> AskHoldsDataAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var answer = await AskHoldsAsync(peer, databaseKey, cancellationToken);
        if (answer is not PeerHolds { Row.Cold: false } held)
        {
            return answer;
        }

        var probed = await ProbePullAsync(peer, databaseKey, cancellationToken);
        return probed is PeerHoldsNothing nothing
            ? nothing with { LostData = held.Row.LastSeq > 0 }
            : probed;
    }

    private string? TraceOf(string databaseKey, PeerHoldAnswer[] answers)
    {
        if (HasIndexedData(databaseKey))
        {
            return HeldHere;
        }

        foreach (var answer in answers)
        {
            if (answer is PeerHoldsNothing { LostData: true } nothing)
            {
                return HeldOn(nothing.Node);
            }
        }

        return null;
    }

    private async ValueTask<BackupCopyOutcome> CatchUpForBackupAsync(string databaseKey, string reason, CancellationToken cancellationToken)
    {
        try
        {
            await FetchAndCompareAsync(databaseKey).WaitAsync(CatchUpBound, _timeProvider, cancellationToken);
        }
        catch (TimeoutException)
        {
            return new BackupCopyUnsettled(databaseKey, $"fetching it from its peers takes longer than {CatchUpBound.TotalSeconds:0} seconds and goes on in the background");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BackupCopyUnsettled(databaseKey, $"fetching it from its peers failed: {ex.GetType().Name}");
        }

        if (HasReadyBackupCopy(databaseKey))
        {
            return new BackupCopyReady(databaseKey);
        }

        if (HasBackupSource(databaseKey) && BehindDepartedOnly(databaseKey) is { Length: > 0 } departed)
        {
            LogBackupMayLack(_logger, databaseKey, string.Join(", ", departed));
            return new BackupCopyReady(databaseKey);
        }

        return new BackupCopyUnsettled(databaseKey, HasBackupSource(databaseKey) ? NotCaughtUp : reason);
    }

    private async Task FetchAndCompareAsync(string databaseKey)
    {
        await SharedCatchUp(databaseKey);
        if (HasBackupSource(databaseKey) && !HasReadyBackupCopy(databaseKey))
        {
            await SharedCatchUp(databaseKey);
        }
    }

    private bool HasBackupSource(string databaseKey) =>
        !_unfinished.Contains(databaseKey) && (_engine.DatabaseExists(databaseKey) || _index.Peek(databaseKey).Cold);

    [LoggerMessage(EventId = 7158, Level = LogLevel.Warning, Message = "Scheduled backup of {DatabaseKey} is made from what this server has; changes that only {Nodes} had, which left the cluster, may be missing in it")]
    private static partial void LogBackupMayLack(ILogger logger, string databaseKey, string nodes);

    [LoggerMessage(EventId = 7111, Level = LogLevel.Warning, Message = "Scheduled backup of {DatabaseKey} not made yet: {Reason}")]
    private static partial void LogBackupSkipped(ILogger logger, string databaseKey, string reason);
}

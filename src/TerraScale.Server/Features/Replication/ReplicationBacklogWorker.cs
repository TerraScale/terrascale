using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBacklogWorker(
    DocumentEngine engine,
    TimeProvider timeProvider,
    ILogger<ReplicationBacklogWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private ReplicationBacklog _reported = ReplicationBacklog.Empty;

    private string? _unreadable;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var retried = await engine.RetryPendingDatabaseDeletesAsync(cancellationToken);
            if (retried is PendingDatabaseDeletesRetried pass && pass.Deleted + pass.Resolved + pass.DeadLettered > 0)
            {
                LogPendingDeletesPass(logger, pass.Attempted, pass.Deleted, pass.Resolved, pass.StillPending, pass.DeadLettered);
            }

            var backlog = await engine.GetReplicationBacklogAsync(cancellationToken);
            switch (backlog)
            {
                case ReplicationBacklog current:
                    Report(current);
                    break;
                case StorageFailure failure when !string.Equals(_unreadable, failure.Detail, StringComparison.Ordinal):
                    _unreadable = failure.Detail;
                    LogBacklogUnreadable(logger, failure.Detail);
                    break;
                case StorageFailure:
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTickCrashed(logger, exception);
        }
    }

    private void Report(ReplicationBacklog current)
    {
        _unreadable = null;
        if (current == _reported)
        {
            return;
        }

        _reported = current;
        if (current == ReplicationBacklog.Empty)
        {
            LogBacklogCleared(logger);
            return;
        }

        LogBacklog(
            logger,
            current.Parked,
            current.DeadLetters,
            current.DatabasesWithBacklog,
            current.PendingDatabaseDeletes,
            current.StoppedStreams,
            current.RetryFailure ?? "none",
            current.PendingDeleteFailure ?? "none");
    }

    [LoggerMessage(EventId = 7140, Level = LogLevel.Warning, Message = "Replication backlog changed: {Parked} parked op(s) and {DeadLetters} dead letter(s) in {Databases} database(s), {PendingDeletes} pending remote database delete(s), {StoppedStreams} stopped stream(s); retry failure: {RetryFailure}; pending-delete pass failure: {PendingDeleteFailure}")]
    private static partial void LogBacklog(ILogger logger, int parked, int deadLetters, int databases, int pendingDeletes, int stoppedStreams, string retryFailure, string pendingDeleteFailure);

    [LoggerMessage(EventId = 7141, Level = LogLevel.Information, Message = "Replication backlog is empty")]
    private static partial void LogBacklogCleared(ILogger logger);

    [LoggerMessage(EventId = 7142, Level = LogLevel.Warning, Message = "Replication backlog could not be read: {Reason}")]
    private static partial void LogBacklogUnreadable(ILogger logger, string reason);

    [LoggerMessage(EventId = 7143, Level = LogLevel.Information, Message = "Pending remote database deletes: {Attempted} attempted, {Deleted} deleted, {Resolved} resolved without a delete, {StillPending} still pending, {DeadLettered} dead-lettered")]
    private static partial void LogPendingDeletesPass(ILogger logger, int attempted, int deleted, int resolved, int stillPending, int deadLettered);

    [LoggerMessage(EventId = 7144, Level = LogLevel.Error, Message = "Replication backlog worker tick failed")]
    private static partial void LogTickCrashed(ILogger logger, Exception exception);
}

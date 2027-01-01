using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan MaxQueueCopyDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QueueCopyLogEvery = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, QueueCopyFailure> _queueCopyFailures = new(StringComparer.Ordinal);

    private sealed record QueueCopyFailure(string Reason, int Attempts, DateTimeOffset NotBefore, DateTimeOffset LoggedAt, bool WaitingForPeer);

    private static string QueueCopyKey(PeerDescriptor peer, string databaseKey) => $"{peer.Node}\n{databaseKey}";

    private async ValueTask<PullStep?> CopyQueuesAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        ReplicationPullResponse response,
        CancellationToken cancellationToken)
    {
        var known = await _engine.QueuesTakenThroughAsync(databaseKey, peer.Node, response.RestoreEpoch, cancellationToken);
        if (known is long through && through >= response.QueueCompactedThrough)
        {
            return null;
        }

        if (_queueCopyFailures.TryGetValue(QueueCopyKey(peer, databaseKey), out var failure) && _timeProvider.GetUtcNow() < failure.NotBefore)
        {
            return PullStep.Stopped(since);
        }

        var path = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.snapshot");
        var summary = await _engine.GetHeldLastPositionAsync(databaseKey, cancellationToken);
        if (summary is StorageFailure unavailable)
        {
            return QueuesNotCopied(peer, databaseKey, since, unavailable.Detail);
        }

        var queuesOnly = summary is DatabaseReplicationSummary { LastSeq: > 0 };
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, path, cancellationToken, queuesOnly);
        switch (downloaded)
        {
            case SnapshotDownloaded file:
                try
                {
                    return await TakeQueuesAsync(peer, databaseKey, since, response, file.FilePath, queuesOnly, cancellationToken);
                }
                finally
                {
                    PeerHttpClient.DiscardFile(file.FilePath);
                }

            case PeerUnreachable unreachable:
                RecordUnreachable(unreachable);
                return PullStep.Stopped(since);
            case PeerRejected rejected:
                RecordRejected(peer, rejected);
                return QueuesNotCopied(peer, databaseKey, since, Describe(rejected));
        }

        return PullStep.Stopped(since);
    }

    private async ValueTask<PullStep?> TakeQueuesAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        ReplicationPullResponse response,
        string path,
        bool queuesOnly,
        CancellationToken cancellationToken)
    {
        if (!queuesOnly)
        {
            switch (await _engine.ImportSnapshotAsync(databaseKey, path, peer.Node, cancellationToken: cancellationToken))
            {
                case SnapshotImported imported:
                    Pulse(databaseKey);
                    return new PullStep(imported.LastSeq, Continue: false, CaughtUp: true, response.OriginMaxHlc ?? -1, response.Exists == true);
                case SnapshotImportRejected { LocalLastSeq: > 0 }:
                    break;
                case SnapshotImportRejected or SnapshotOutdated:
                    return PullStep.Stopped(since);
                case StorageFailure failure:
                    return QueuesNotCopied(peer, databaseKey, since, failure.Detail);
            }
        }

        var taken = await _engine.TakeNewerQueuesAsync(databaseKey, path, peer.Node, response.RestoreEpoch, response.QueueCompactedThrough, cancellationToken);
        switch (taken)
        {
            case QueuesTaken done:
                _queueCopyFailures.TryRemove(QueueCopyKey(peer, databaseKey), out _);
                LogQueuesCopied(_logger, done.Queues, databaseKey, peer.Node);
                return null;
            case QueueChangesUnseen unseen:
                return QueuesNotCopied(peer, databaseKey, since, $"Queue '{unseen.Queue}' has changes of this server that {unseen.PeerNode} has not read yet.", waitingForPeer: true);
            case StorageFailure failure:
                return QueuesNotCopied(peer, databaseKey, since, failure.Detail);
        }

        return PullStep.Stopped(since);
    }

    internal void PeerReadQueueChanges(PeerDescriptor peer, string databaseKey)
    {
        var key = QueueCopyKey(peer, databaseKey);
        if (_queueCopyFailures.TryGetValue(key, out var failure) && failure.WaitingForPeer
            && _queueCopyFailures.TryUpdate(key, failure with { NotBefore = DateTimeOffset.MinValue, WaitingForPeer = false }, failure))
        {
            RequestCatchUp(databaseKey);
        }
    }

    private PullStep QueuesNotCopied(PeerDescriptor peer, string databaseKey, long since, string reason, bool waitingForPeer = false)
    {
        var now = _timeProvider.GetUtcNow();
        var key = QueueCopyKey(peer, databaseKey);
        var known = _queueCopyFailures.GetValueOrDefault(key);
        var attempts = (known?.Attempts ?? 0) + 1;
        var logs = known is null || !string.Equals(known.Reason, reason, StringComparison.Ordinal) || now - known.LoggedAt >= QueueCopyLogEvery;
        var delay = TimeSpan.FromSeconds(Math.Min(MaxQueueCopyDelay.TotalSeconds, Math.Pow(2, Math.Min(attempts, 10))));
        _queueCopyFailures[key] = new QueueCopyFailure(reason, attempts, now + delay, logs ? now : known!.LoggedAt, waitingForPeer);
        if (logs)
        {
            LogQueuesNotCopied(_logger, databaseKey, peer.Node, reason, attempts);
        }

        return PullStep.Stopped(since);
    }

    [LoggerMessage(EventId = 7187, Level = LogLevel.Information, Message = "Copied {Queues} newer queue(s) of {DatabaseKey} from {PeerNode}, whose change log no longer holds every queue change since this server last read it")]
    private static partial void LogQueuesCopied(ILogger logger, int queues, string databaseKey, string peerNode);

    [LoggerMessage(EventId = 7188, Level = LogLevel.Error, Message = "{DatabaseKey} cannot catch up from {PeerNode}, because its queues could not be copied: {Reason} (attempt {Attempt}). This server keeps answering with old data for it and tries again")]
    private static partial void LogQueuesNotCopied(ILogger logger, string databaseKey, string peerNode, string reason, int attempt);
}

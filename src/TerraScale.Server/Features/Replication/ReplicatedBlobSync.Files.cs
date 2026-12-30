using System.Collections.Concurrent;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicatedBlobSync
{
    private const int FileOpLogPageSize = 200;
    private const int MaxFileOpLogPagesPerTick = 20;
    private const int FileSnapshotPageSize = 500;
    private const int MaxFileSnapshotPagesPerTick = 20;
    private const int MaxFileStorageRetries = 5;
    private static readonly TimeSpan CaughtUpRefresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FileRetryBase = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FileRetryCap = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, FileSnapshotProgress> _fileSnapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _olderFormatPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _fileSyncFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FileRetry> _fileRetries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _fileStorageFailures = new(StringComparer.Ordinal);

    public long FileReconcileHeldBuckets => fileCatalog.ReconcileHoldCount;

    public string? FileOpLogHold => fileCatalog.OpLogHoldStatus;

    public ValueTask<CatalogUnitOutcome> ForgetPeerAsync(string peerNode, CancellationToken cancellationToken)
    {
        _fileSnapshots.TryRemove(peerNode, out _);
        _olderFormatPeers.TryRemove(peerNode, out _);
        _fileSyncFailures.TryRemove(peerNode, out _);
        _fileRetries.TryRemove(peerNode, out _);
        _fileStorageFailures.TryRemove(peerNode, out _);
        discovery.SetStreamIssue(peerNode, null);
        return fileCatalog.ForgetPeerAsync(peerNode, cancellationToken);
    }

    public async ValueTask<bool> SyncPeerFilesAsync(
        PeerDescriptor peer,
        CancellationToken cancellationToken,
        bool forceRefreshCursor = false,
        ReplicationFileHead? advertised = null)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        discovery.NoteFileContact(peer.Node);
        if (!forceRefreshCursor && _fileRetries.TryGetValue(peer.Node, out var retry) && timeProvider.GetUtcNow().ToUnixTimeMilliseconds() < retry.RetryAtMs)
        {
            return true;
        }

        if (_fileSnapshots.TryGetValue(peer.Node, out var inProgress))
        {
            return await ContinueFileSnapshotAsync(peer, inProgress, cancellationToken);
        }

        var stored = await fileCatalog.GetPeerCursorAsync(peer.Node, cancellationToken);
        if (stored is FileCatalogStorageError cursorFailure)
        {
            return RecordFileSyncFailure(peer.Node, cursorFailure.Message);
        }

        FilePeerCursor? cursor = stored switch
        {
            FilePeerCursor found => found,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };

        var afterSeq = cursor?.LastSeq ?? 0L;
        var lastHlc = cursor?.LastHlc ?? 0L;
        var fetchDue = false;
        var waiting = _olderFormatPeers.TryGetValue(peer.Node, out var heldCatalogId);
        if (!forceRefreshCursor && !waiting && AtAdvertisedHead(cursor, advertised))
        {
            fileCatalog.NotePeerCatalogFormat(peer.Node, newFormat: true);
            ClearFileSyncFailure(peer.Node);
            fileCatalog.NotePeerSynced(peer.Node);
            return true;
        }
        for (var pageIndex = 0; pageIndex < MaxFileOpLogPagesPerTick; pageIndex++)
        {
            var pulled = await client.PullFileOpLogAsync(peer, afterSeq, waiting ? 1 : FileOpLogPageSize, cancellationToken);
            var page = pulled switch
            {
                FileOpLogPageResponse response => response,
                PeerRouteMissing => HoldOlderFormat(peer.Node, string.Empty, "its file op log answers 404"),
                PeerUnreachable unreachable => LogFilePullFailure(peer.Node, unreachable.Reason),
                PeerRejected rejected => RetryFileSync<FileOpLogPageResponse>(peer.Node, $"its file op log answers {rejected.StatusCode}: {rejected.Reason}"),
            };
            if (page is null)
            {
                return !fetchDue;
            }

            if (page.CatalogId is not { Length: > 0 })
            {
                HoldOlderFormat(peer.Node, string.Empty, "its file op log carries no catalog id");
                return !fetchDue;
            }

            if (waiting)
            {
                if (string.Equals(page.CatalogId, heldCatalogId, StringComparison.Ordinal))
                {
                    return !fetchDue;
                }

                waiting = false;
                _olderFormatPeers.TryRemove(peer.Node, out _);
                LogPeerFormatResumed(logger, peer.Node, page.CatalogId);
                cursor = null;
            }

            fileCatalog.NotePeerCatalogFormat(peer.Node, newFormat: true);

            if (cursor is null
                || !string.Equals(page.CatalogId, cursor.CatalogId, StringComparison.Ordinal)
                || afterSeq > page.HeadSeq
                || afterSeq < page.OldestSeq - 1
                || (page.AfterSeqHlc is { } afterSeqHlc && afterSeqHlc != lastHlc))
            {
                LogFileSnapshotStarted(logger, peer.Node, page.CatalogId, page.HeadSeq);
                var progress = new FileSnapshotProgress(page.CatalogId, page.HeadSeq, page.HeadHlc, page.ClockHlc, null, FileSnapshotCursor.Start);
                _fileSnapshots[peer.Node] = progress;
                return await ContinueFileSnapshotAsync(peer, progress, cancellationToken) && !fetchDue;
            }

            if (page.Items.Count == 0)
            {
                ClearFileSyncFailure(peer.Node);
                fileCatalog.NotePeerSynced(peer.Node);
                if (!forceRefreshCursor && timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - cursor.CaughtUpAtMs < (long)CaughtUpRefresh.TotalMilliseconds)
                {
                    return !fetchDue;
                }

                var refreshed = await fileCatalog.SavePeerCursorAsync(
                    new FilePeerCursorAdvance(peer.Node, page.CatalogId, afterSeq, lastHlc, page.ClockHlc),
                    cancellationToken);
                return refreshed switch
                {
                    bool => !fetchDue,
                    FileCatalogStorageError failure => RecordFileSyncFailure(peer.Node, failure.Message),
                };
            }

            var tailHlc = page.Items[^1].Hlc;
            var applied = await fileCatalog.ApplyRemoteOpsAsync(
                page.Items,
                new FilePeerCursorAdvance(peer.Node, page.CatalogId, page.LastSeq, tailHlc, page.HasMore ? null : page.ClockHlc),
                cancellationToken);
            var applyStep = applied switch
            {
                FileOpOlderFormat older => HoldOlderFormatOp(peer.Node, page.CatalogId, older.Reason, fetchDue),
                FileOpRejected rejected => RetryOpSync(peer.Node, rejected.Reason, fetchDue),
                FileCatalogStorageError failure when _fileStorageFailures.AddOrUpdate(peer.Node, 1, static (_, count) => count + 1) < MaxFileStorageRetries
                    => RetryOpSync(peer.Node, failure.Message, fetchDue),
                FileCatalogStorageError failure => await EscapeToSnapshotAsync(peer, page, failure.Message, fetchDue, cancellationToken),
                bool => (bool?)null,
            };
            if (applyStep is { } stopResult)
            {
                return stopResult;
            }

            ClearFileSyncFailure(peer.Node);
            afterSeq = page.LastSeq;
            lastHlc = tailHlc;
            fetchDue |= SignalOpEffects(page.Items);
            if (!page.HasMore)
            {
                return !fetchDue;
            }
        }

        return !fetchDue;
    }

    public async ValueTask<bool> KeepPushedAsync(string peerNode, IReadOnlyList<FileOpLogRecord> ops, CancellationToken cancellationToken)
    {
        var applied = await fileCatalog.ApplyRemoteOpsAsync(ops, advance: null, cancellationToken);
        var refused = applied switch
        {
            bool => null,
            FileOpOlderFormat older => older.Reason,
            FileOpRejected rejected => rejected.Reason,
            FileCatalogStorageError failure => failure.Message,
        };
        if (refused is not null)
        {
            LogPushedFilesRefused(logger, peerNode, ops.Count, refused);
            return false;
        }

        SignalOpEffects(ops);
        return true;
    }

    private bool AtAdvertisedHead(FilePeerCursor? cursor, ReplicationFileHead? advertised) =>
        cursor is not null
        && advertised is not null
        && string.Equals(cursor.CatalogId, advertised.CatalogId, StringComparison.Ordinal)
        && cursor.LastSeq == advertised.HeadSeq
        && cursor.LastHlc == advertised.HeadHlc
        && timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - cursor.CaughtUpAtMs < (long)CaughtUpRefresh.TotalMilliseconds;

    private async ValueTask<bool> ContinueFileSnapshotAsync(
        PeerDescriptor peer,
        FileSnapshotProgress progress,
        CancellationToken cancellationToken)
    {
        for (var pageIndex = 0; pageIndex < MaxFileSnapshotPagesPerTick; pageIndex++)
        {
            var pulled = await client.PullFileSnapshotAsync(peer, progress.Cursor, FileSnapshotPageSize, cancellationToken);
            var page = pulled switch
            {
                FileSnapshotPageResponse response => response,
                PeerRouteMissing => HoldOlderFormatSnapshot(peer.Node, progress.CatalogId),
                PeerUnreachable unreachable => LogSnapshotPullFailure(peer.Node, unreachable.Reason),
                PeerRejected rejected => RetryFileSync<FileSnapshotPageResponse>(peer.Node, $"its file catalog snapshot answers {rejected.StatusCode}: {rejected.Reason}"),
            };
            if (page is null)
            {
                return true;
            }

            if (!string.Equals(page.CatalogId, progress.CatalogId, StringComparison.Ordinal))
            {
                _fileSnapshots.TryRemove(peer.Node, out _);
                return true;
            }

            var next = new FileSnapshotCursor(page.NextPhase, page.NextAfterBucketId, page.NextAfterKey);
            var applied = await fileCatalog.ApplySnapshotPageAsync(
                new FileSnapshotPageApply(peer.Node, progress.CatalogId, progress.Cursor, next, page.Horizon, page.Items),
                cancellationToken);
            var snapshotStep = applied switch
            {
                FileOpOlderFormat older => HoldOlderFormatSnapshotStep(peer.Node, progress.CatalogId, older.Reason),
                FileOpRejected rejected => RetrySnapshotSync(peer.Node, rejected.Reason),
                FileCatalogStorageError failure => RetrySnapshotSync(peer.Node, failure.Message),
                bool => false,
            };
            if (snapshotStep)
            {
                return true;
            }

            ClearFileSyncFailure(peer.Node);
            SignalOpEffects(page.Items);
            progress = progress with { Horizon = progress.Horizon ?? page.Horizon, Cursor = next };
            _fileSnapshots[peer.Node] = progress;
            if (page.NextPhase == FileSnapshotPhase.Done)
            {
                return await CompleteFileSnapshotAsync(peer, progress, cancellationToken);
            }
        }

        return true;
    }

    private async ValueTask<bool> CompleteFileSnapshotAsync(
        PeerDescriptor peer,
        FileSnapshotProgress progress,
        CancellationToken cancellationToken)
    {
        var saved = await fileCatalog.CompleteSnapshotAsync(
            new FilePeerCursorAdvance(peer.Node, progress.CatalogId, progress.HeadSeq, progress.HeadHlc, progress.ClockHlc),
            progress.Horizon ?? 0L,
            cancellationToken);
        var saveError = saved switch
        {
            bool => null,
            FileCatalogStorageError failure => failure.Message,
        };
        if (saveError is not null)
        {
            return RecordFileSyncFailure(peer.Node, saveError);
        }

        _fileSnapshots.TryRemove(peer.Node, out _);
        ClearFileSyncFailure(peer.Node);

        LogFileSnapshotCompleted(logger, peer.Node, progress.CatalogId, progress.HeadSeq);
        return false;
    }

    private bool SignalOpEffects(IReadOnlyList<FileOpLogRecord> ops)
    {
        var fetchDue = false;
        var deleted = false;
        var purge = false;
        for (var i = 0; i < ops.Count; i++)
        {
            fetchDue |= ops[i].Kind == FileOpKind.ObjectPut;
            deleted |= ops[i].Kind == FileOpKind.ObjectDelete;
            purge |= ops[i].Kind is FileOpKind.BucketDelete or FileOpKind.ProjectPurge;
        }

        if (purge)
        {
            files.SignalJobs();
        }
        else if (deleted)
        {
            files.SignalDeleteJobs();
        }

        return fetchDue;
    }

    private T? RetryFileSync<T>(string peerNode, string reason)
        where T : class
    {
        var failures = (_fileRetries.TryGetValue(peerNode, out var previous) ? previous.Failures : 0) + 1;
        var delay = TimeSpan.FromTicks(Math.Min(FileRetryCap.Ticks, FileRetryBase.Ticks << Math.Min(failures - 1, 16)));
        _fileRetries[peerNode] = new FileRetry(failures, timeProvider.GetUtcNow().Add(delay).ToUnixTimeMilliseconds());
        RecordFileSyncFailure(peerNode, reason);
        return null;
    }

    private bool RecordFileSyncFailure(string peerNode, string reason)
    {
        if (!_fileSyncFailures.TryGetValue(peerNode, out var previous) || !string.Equals(previous, reason, StringComparison.Ordinal))
        {
            _fileSyncFailures[peerNode] = reason;
            LogFileSyncFailed(logger, peerNode, reason);
        }

        discovery.SetStreamIssue(peerNode, $"File catalog sync is stuck: {reason}");
        return true;
    }

    private void ClearFileSyncFailure(string peerNode)
    {
        _fileSyncFailures.TryRemove(peerNode, out _);
        _fileRetries.TryRemove(peerNode, out _);
        _fileStorageFailures.TryRemove(peerNode, out _);
        discovery.SetStreamIssue(peerNode, fileCatalog.ReconcileHoldStatus(peerNode));
    }

    private FileOpLogPageResponse? HoldOlderFormat(string peerNode, string catalogId, string reason)
    {
        _fileSnapshots.TryRemove(peerNode, out _);
        fileCatalog.NotePeerOlderFormat(peerNode);
        fileCatalog.NotePeerCatalogFormat(peerNode, newFormat: false);
        if (_olderFormatPeers.TryAdd(peerNode, catalogId))
        {
            LogPeerOlderFormat(logger, peerNode, reason);
        }
        else
        {
            _olderFormatPeers[peerNode] = catalogId;
        }

        discovery.SetStreamIssue(peerNode, $"peer on an older file-catalog format: {peerNode}");
        return null;
    }

    private FileSnapshotPageResponse? HoldOlderFormatSnapshot(string peerNode, string catalogId)
    {
        HoldOlderFormat(peerNode, catalogId, "its file catalog snapshot answers 404");
        return null;
    }

    private bool? HoldOlderFormatOp(string peerNode, string catalogId, string reason, bool fetchDue)
    {
        HoldOlderFormat(peerNode, catalogId, reason);
        return !fetchDue;
    }

    private bool? RetryOpSync(string peerNode, string reason, bool fetchDue)
    {
        RetryFileSync<FileOpLogPageResponse>(peerNode, reason);
        return !fetchDue;
    }

    private async ValueTask<bool?> EscapeToSnapshotAsync(
        PeerDescriptor peer,
        FileOpLogPageResponse page,
        string reason,
        bool fetchDue,
        CancellationToken cancellationToken)
    {
        _fileStorageFailures.TryRemove(peer.Node, out _);
        LogFileApplyEscape(logger, peer.Node, MaxFileStorageRetries, reason);
        var escape = new FileSnapshotProgress(page.CatalogId, page.HeadSeq, page.HeadHlc, page.ClockHlc, null, FileSnapshotCursor.Start);
        _fileSnapshots[peer.Node] = escape;
        return await ContinueFileSnapshotAsync(peer, escape, cancellationToken) && !fetchDue;
    }

    private bool HoldOlderFormatSnapshotStep(string peerNode, string catalogId, string reason)
    {
        HoldOlderFormat(peerNode, catalogId, reason);
        return true;
    }

    private bool RetrySnapshotSync(string peerNode, string reason)
    {
        RetryFileSync<FileSnapshotPageResponse>(peerNode, reason);
        return true;
    }

    private FileOpLogPageResponse? LogFilePullFailure(string peerNode, string reason)
    {
        LogFileOpLogPullFailed(logger, peerNode, reason);
        discovery.SetStreamIssue(peerNode, $"File catalog pull failed: {reason}");
        return null;
    }

    private FileSnapshotPageResponse? LogSnapshotPullFailure(string peerNode, string reason)
    {
        LogFileOpLogPullFailed(logger, peerNode, reason);
        discovery.SetStreamIssue(peerNode, $"File catalog pull failed: {reason}");
        return null;
    }

    private sealed record FileSnapshotProgress(string CatalogId, long HeadSeq, long HeadHlc, long ClockHlc, long? Horizon, FileSnapshotCursor Cursor);

    private sealed record FileRetry(int Failures, long RetryAtMs);

    [LoggerMessage(EventId = 7133, Level = LogLevel.Warning, Message = "Pulling the file catalog from peer {PeerNode} failed: {Reason}")]
    private static partial void LogFileOpLogPullFailed(ILogger logger, string peerNode, string reason);

    [LoggerMessage(EventId = 7134, Level = LogLevel.Warning, Message = "Syncing the file catalog from peer {PeerNode} failed: {Reason}")]
    private static partial void LogFileSyncFailed(ILogger logger, string peerNode, string reason);

    [LoggerMessage(EventId = 7135, Level = LogLevel.Information, Message = "Copying the file catalog of peer {PeerNode} (catalog {CatalogId}, head {HeadSeq})")]
    private static partial void LogFileSnapshotStarted(ILogger logger, string peerNode, string catalogId, long headSeq);

    [LoggerMessage(EventId = 7139, Level = LogLevel.Warning, Message = "Peer {PeerNode} is on an older file-catalog format ({Reason}); file sync from it waits, without retrying, until its catalog id changes")]
    private static partial void LogPeerOlderFormat(ILogger logger, string peerNode, string reason);

    [LoggerMessage(EventId = 7153, Level = LogLevel.Information, Message = "Peer {PeerNode} now serves file catalog {CatalogId}; leaving the older-format wait and copying its catalog")]
    private static partial void LogPeerFormatResumed(ILogger logger, string peerNode, string catalogId);

    [LoggerMessage(EventId = 7154, Level = LogLevel.Warning, Message = "Applying file ops from peer {PeerNode} failed {Attempts} times in a row ({Reason}); copying its catalog instead so later writes keep flowing")]
    private static partial void LogFileApplyEscape(ILogger logger, string peerNode, int attempts, string reason);

    [LoggerMessage(EventId = 7136, Level = LogLevel.Information, Message = "Copied the file catalog of peer {PeerNode} (catalog {CatalogId}, head {HeadSeq})")]
    private static partial void LogFileSnapshotCompleted(ILogger logger, string peerNode, string catalogId, long headSeq);

    [LoggerMessage(EventId = 7196, Level = LogLevel.Warning, Message = "Replication did not keep {Count} file entries that {Node} sent before it stopped; they are read from it after its next start: {Reason}")]
    private static partial void LogPushedFilesRefused(ILogger logger, string node, int count, string reason);
}

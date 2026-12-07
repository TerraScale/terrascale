using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PendingObjectDelete(string OpId, string ProjectId, string Bucket, string Key);

public readonly record struct PendingBucketDelete(string OpId, string ProjectId, string Bucket);

public readonly record struct PendingProjectDelete(string OpId, string ProjectId);

public sealed record PendingBlobDeletes(
    IReadOnlyList<PendingObjectDelete> Objects,
    IReadOnlyList<PendingBucketDelete> Buckets)
{
    public static PendingBlobDeletes None { get; } = new([], []);

    public IReadOnlyList<PendingProjectDelete> Projects { get; init; } = [];
}

public sealed partial class ReplicatedBlobSync(
    DocumentEngine engine,
    FileCatalogStore fileCatalog,
    FileObjectService files,
    PeerHttpClient client,
    PeerDiscovery discovery,
    ILogger<ReplicatedBlobSync> logger) : IDisposable
{
    public const string ProjectsCollection = "projects";

    private const int HealPageSize = 500;
    private const int FileOpLogPageSize = 200;
    private const int MaxFileOpLogPagesPerTick = 20;

    private readonly ConcurrentDictionary<string, (long Hlc, long Seq)> _fileOpCursors = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    public ValueTask<PendingBlobDeletes> CollectPendingDeletesAsync(
        IReadOnlyList<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return ValueTask.FromResult(PendingBlobDeletes.None);
        }

        List<PendingProjectDelete>? projects = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                && string.Equals(entry.Collection, ProjectsCollection, StringComparison.Ordinal)
                && entry.DocId is { Length: > 0 } docId)
            {
                projects ??= [];
                projects.Add(new PendingProjectDelete(entry.OpId, docId));
            }
        }

        return ValueTask.FromResult(projects is null
            ? PendingBlobDeletes.None
            : new PendingBlobDeletes([], []) { Projects = projects });
    }

    public void ApplyDeletes(PendingBlobDeletes pending, IReadOnlySet<string> appliedOpIds)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(appliedOpIds);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        for (var i = 0; i < pending.Projects.Count; i++)
        {
            var item = pending.Projects[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                _ = PurgeProjectFilesBackgroundAsync(item.ProjectId);
            }
        }
    }

    public ValueTask<bool> FetchAppliedObjectsAsync(
        IReadOnlyList<OpLogEntry> applied,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(applied);
        cancellationToken.ThrowIfCancellationRequested();
        if (files.IsRemoteEnabled || applied.Count == 0 || discovery.GetPeers().Count == 0)
        {
            return ValueTask.FromResult(true);
        }

        _ = sourcePeerNode;
        return ValueTask.FromResult(true);
    }

    public async ValueTask<bool> SyncPeerFilesAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var cursor = _fileOpCursors.GetOrAdd(peer.Node, static _ => (0L, 0L));
        var allBlobsSynced = true;
        for (var pageIndex = 0; pageIndex < MaxFileOpLogPagesPerTick; pageIndex++)
        {
            var pulled = await client.PullFileOpLogAsync(peer, cursor.Hlc, cursor.Seq, FileOpLogPageSize, cancellationToken);
            FileOpLogPageResponse? page = pulled switch
            {
                FileOpLogPageResponse response => response,
                PeerUnreachable unreachable => LogFileOpLogPullFailure(peer.Node, unreachable.Reason),
                PeerRejected rejected => LogFileOpLogPullFailure(peer.Node, rejected.Reason),
            };
            if (page is null)
            {
                return false;
            }

            if (page.Items.Count == 0)
            {
                return allBlobsSynced;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var op = page.Items[i];
                var applied = await fileCatalog.ApplyRemoteOpAsync(op, cancellationToken);
                var applyError = applied switch
                {
                    bool => null,
                    FileCatalogStorageError failure => failure.Message,
                };
                if (applyError is not null)
                {
                    LogFileOpApplyFailed(logger, peer.Node, op.Seq, applyError);
                    return false;
                }

                if (op.Kind == FileOpKind.ObjectPut
                    && !files.IsRemoteEnabled
                    && op.StorageKey is { Length: > 0 } storageKey
                    && op.ObjectKey is { Length: > 0 } objectKey)
                {
                    if (!await files.BlobExistsLocallyOrRemotelyAsync(storageKey, cancellationToken))
                    {
                        allBlobsSynced &= await TryFetchReplicatedObjectBlobAsync(op.BucketId, objectKey, op.OriginNode, peer.Node, cancellationToken);
                    }
                }
                else if (op.Kind is FileOpKind.ObjectDelete or FileOpKind.BucketDelete or FileOpKind.ProjectPurge)
                {
                    files.SignalJobs();
                }

                cursor = (op.Hlc, op.Seq);
                _fileOpCursors[peer.Node] = cursor;
            }

            if (!page.HasMore)
            {
                return allBlobsSynced;
            }
        }

        return false;
    }

    public async ValueTask<bool> HealMissingBlobsAsync(CancellationToken cancellationToken)
    {
        if (files.IsRemoteEnabled || discovery.GetPeers().Count == 0)
        {
            return true;
        }

        var complete = true;
        var offset = 0;
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                ProjectsCollection,
                new QueryRequest(Sort: [new SortSpec("id")], Limit: HealPageSize, Offset: offset),
                cancellationToken);
            var projects = page switch
            {
                QueryResponse response => response.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => [],
            };

            for (var i = 0; i < projects.Count; i++)
            {
                complete &= await HealProjectBlobsAsync(projects[i].Id, cancellationToken);
            }

            if (projects.Count < HealPageSize)
            {
                return complete;
            }

            offset += projects.Count;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private async Task PurgeProjectFilesBackgroundAsync(string projectId)
    {
        try
        {
            var outcome = await fileCatalog.DeleteProjectFilesAsync(projectId, _shutdown.Token);
            var error = outcome switch
            {
                bool => null,
                FileCatalogStorageError failure => failure.Message,
            };
            if (error is not null)
            {
                LogProjectPurgeFailed(logger, projectId, error);
                return;
            }

            files.SignalJobs();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProjectPurgeFailed(logger, projectId, ex.Message);
        }
    }

    private async ValueTask<bool> HealProjectBlobsAsync(string projectId, CancellationToken cancellationToken)
    {
        var bucketsOutcome = await fileCatalog.ListAllBucketsAsync(projectId, cancellationToken);
        var buckets = bucketsOutcome switch
        {
            FileBucketListPage page => page.Items,
            FileCatalogStorageError => null,
        };
        if (buckets is null)
        {
            return false;
        }

        var complete = true;
        for (var i = 0; i < buckets.Count; i++)
        {
            complete &= await HealBucketBlobsAsync(buckets[i].Id, cancellationToken);
        }

        return complete;
    }

    private async ValueTask<bool> HealBucketBlobsAsync(string bucketId, CancellationToken cancellationToken)
    {
        var complete = true;
        string? cursor = null;
        while (true)
        {
            var objectsOutcome = await fileCatalog.ListObjectsAsync(
                bucketId,
                prefix: null,
                delimiter: null,
                limit: HealPageSize,
                afterKeyCursor: cursor,
                cancellationToken: cancellationToken);
            var page = objectsOutcome switch
            {
                FileObjectListPage found => found,
                FileCatalogStorageError => null,
            };
            if (page is null)
            {
                return false;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var item = page.Items[i];
                if (await files.BlobExistsLocallyOrRemotelyAsync(item.StorageKey, cancellationToken))
                {
                    continue;
                }

                complete &= await DownloadFromPeersAsync(item, preferredNodes: null, cancellationToken);
            }

            if (page.NextCursor is not { Length: > 0 } nextCursor)
            {
                return complete;
            }

            cursor = nextCursor;
        }
    }

    private async ValueTask<bool> TryFetchReplicatedObjectBlobAsync(
        string bucketId,
        string objectKey,
        string originNode,
        string sourcePeerNode,
        CancellationToken cancellationToken)
    {
        var lookup = await fileCatalog.GetObjectAsync(bucketId, objectKey, cancellationToken);
        return lookup switch
        {
            FileObjectRecord item => await files.BlobExistsLocallyOrRemotelyAsync(item.StorageKey, cancellationToken)
                || await DownloadFromPeersAsync(item, [originNode, sourcePeerNode], cancellationToken),
            FileCatalogNotFound => true,
            FileCatalogStorageError => false,
        };
    }

    private async ValueTask<bool> DownloadFromPeersAsync(
        FileObjectRecord item,
        IReadOnlyList<string>? preferredNodes,
        CancellationToken cancellationToken)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal);
        if (preferredNodes is { Count: > 0 })
        {
            for (var i = 0; i < preferredNodes.Count; i++)
            {
                var node = preferredNodes[i];
                if (string.IsNullOrEmpty(node) || !tried.Add(node))
                {
                    continue;
                }

                if (discovery.Find(node) is { } preferred
                    && discovery.IsReachable(preferred.Node)
                    && await TryDownloadFromPeerAsync(preferred, item, cancellationToken))
                {
                    return true;
                }
            }
        }

        var peers = discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!tried.Add(peers[i].Node) || !discovery.IsReachable(peers[i].Node))
            {
                continue;
            }

            if (await TryDownloadFromPeerAsync(peers[i], item, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<bool> TryDownloadFromPeerAsync(
        PeerDescriptor peer,
        FileObjectRecord item,
        CancellationToken cancellationToken)
    {
        var downloaded = await client.DownloadBlobAsync(peer, item.ProjectId, item.BucketName, item.Key, cancellationToken);
        return downloaded switch
        {
            BlobDownloaded file => await InstallVerifiedAsync(item, file, cancellationToken),
            PeerBlobNotFound => false,
            PeerBlobIoFailure => false,
            PeerUnreachable => false,
            PeerRejected => false,
        };
    }

    private async ValueTask<bool> InstallVerifiedAsync(FileObjectRecord item, BlobDownloaded file, CancellationToken cancellationToken)
    {
        try
        {
            if (item.Sha256 is { Length: > 0 } expected && !string.Equals(file.Sha256, expected, StringComparison.OrdinalIgnoreCase))
            {
                LogChecksumMismatch(logger, item.Key, expected, file.Sha256);
                return false;
            }

            await using var source = new FileStream(file.TempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var written = await files.StoreReplicatedBlobAsync(
                item.StorageKey,
                source,
                item.ContentType,
                file.SizeBytes,
                item.Sha256,
                cancellationToken);
            return written switch
            {
                ObjectPutResult => true,
                FileBlobInvalidKey => false,
                FileBlobIoFailure io => LogInstallFailure(item.Key, io.Message),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogInstallFailed(logger, item.Key, ex.Message);
            return false;
        }
        finally
        {
            PeerHttpClient.DiscardFile(file.TempPath);
        }
    }

    private FileOpLogPageResponse? LogFileOpLogPullFailure(string peerNode, string reason)
    {
        LogFileOpLogPullFailed(logger, peerNode, reason);
        return null;
    }

    private bool LogInstallFailure(string key, string reason)
    {
        LogInstallFailed(logger, key, reason);
        return false;
    }

    [LoggerMessage(EventId = 7130, Level = LogLevel.Warning, Message = "Replicated blob {Key} checksum mismatch (expected {Expected}, received {Actual}); keeping the live copy")]
    private static partial void LogChecksumMismatch(ILogger logger, string key, string expected, string actual);

    [LoggerMessage(EventId = 7131, Level = LogLevel.Warning, Message = "Installing replicated blob {Key} failed: {Reason}")]
    private static partial void LogInstallFailed(ILogger logger, string key, string reason);

    [LoggerMessage(EventId = 7132, Level = LogLevel.Warning, Message = "Failed to purge replicated files for deleted project {ProjectId}: {Reason}")]
    private static partial void LogProjectPurgeFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(EventId = 7133, Level = LogLevel.Warning, Message = "Pulling file oplog from peer {PeerNode} failed: {Reason}")]
    private static partial void LogFileOpLogPullFailed(ILogger logger, string peerNode, string reason);

    [LoggerMessage(EventId = 7134, Level = LogLevel.Warning, Message = "Applying replicated file op {Seq} from peer {PeerNode} failed: {Reason}")]
    private static partial void LogFileOpApplyFailed(ILogger logger, string peerNode, long seq, string reason);
}

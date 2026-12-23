using System.Collections.Concurrent;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PendingProjectDelete(string OpId, string ProjectId);

public sealed record PendingBlobDeletes(
    IReadOnlyList<PendingProjectDelete> Projects,
    IReadOnlyList<string> LegacyBridgeOpIds)
{
    public static PendingBlobDeletes None { get; } = new([], []);
}

public readonly union PendingDeletesOutcome(
    PendingBlobDeletes,
    FileCatalogStorageError);

public sealed partial class ReplicatedBlobSync(
    FileCatalogStore fileCatalog,
    FileObjectService files,
    PeerHttpClient client,
    PeerDiscovery discovery,
    TimeProvider timeProvider,
    ILogger<ReplicatedBlobSync> logger) : IDisposable
{
    public const string ProjectsCollection = "projects";

    public FileCatalogStore FileCatalog => fileCatalog;

    private static readonly TimeSpan SilentPeerPause = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, long> _silentPeers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    public async ValueTask<PendingDeletesOutcome> CollectPendingDeletesAsync(
        IReadOnlyList<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return PendingBlobDeletes.None;
        }

        List<PendingProjectDelete>? projects = null;
        List<LegacyBridgeOp>? bridge = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.DocId is not { Length: > 0 } docId)
            {
                continue;
            }

            var isDelete = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
            if (isDelete && string.Equals(entry.Collection, ProjectsCollection, StringComparison.Ordinal))
            {
                projects ??= [];
                projects.Add(new PendingProjectDelete(entry.OpId, docId));
                continue;
            }

            if (!FileCatalogStore.IsLegacyFileCollection(entry.Collection))
            {
                continue;
            }

            LegacyFileDelete? resolved = null;
            if (isDelete)
            {
                var resolvedOutcome = await fileCatalog.ResolveLegacyDeleteAsync(entry.Collection, docId, entry.Hlc, entry.OriginNode, cancellationToken);
                var resolveFailure = resolvedOutcome switch
                {
                    FileCatalogStorageError resolveError => resolveError,
                    LegacyFileDelete => (FileCatalogStorageError?)null,
                    FileCatalogNotFound => (FileCatalogStorageError?)null,
                };
                if (resolveFailure is { } failed)
                {
                    LogLegacyBridgeFailed(logger, 1, failed.Message);
                    return failed;
                }

                resolved = resolvedOutcome switch
                {
                    LegacyFileDelete found => found,
                    FileCatalogNotFound => null,
                    FileCatalogStorageError => null,
                };
            }

            bridge ??= [];
            bridge.Add(new LegacyBridgeOp(entry.OpId, entry.Collection, docId, isDelete, resolved));
        }

        if (bridge is not null)
        {
            var enqueued = await fileCatalog.EnqueueLegacyBridgeAsync(bridge, cancellationToken);
            var enqueueFailure = enqueued switch
            {
                bool => (FileCatalogStorageError?)null,
                FileCatalogStorageError enqueueError => enqueueError,
            };
            if (enqueueFailure is { } failed)
            {
                LogLegacyBridgeFailed(logger, bridge.Count, failed.Message);
                return failed;
            }
        }

        if (projects is null && bridge is null)
        {
            return PendingBlobDeletes.None;
        }

        var bridgeOpIds = new string[bridge?.Count ?? 0];
        for (var i = 0; i < bridgeOpIds.Length; i++)
        {
            bridgeOpIds[i] = bridge![i].OpId;
        }

        return new PendingBlobDeletes(projects ?? [], bridgeOpIds);
    }

    public async ValueTask ApplyDeletesAsync(
        PendingBlobDeletes pending,
        IReadOnlySet<string> appliedOpIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(appliedOpIds);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var armed = new List<string>(pending.LegacyBridgeOpIds.Count);
        for (var i = 0; i < pending.LegacyBridgeOpIds.Count; i++)
        {
            if (appliedOpIds.Contains(pending.LegacyBridgeOpIds[i]))
            {
                armed.Add(pending.LegacyBridgeOpIds[i]);
            }
        }

        if (armed.Count > 0)
        {
            var applied = await fileCatalog.ArmLegacyBridgeAsync(armed, cancellationToken);
            var armFailure = applied switch
            {
                bool => (FileCatalogStorageError?)null,
                FileCatalogStorageError failure => failure,
            };
            if (armFailure is { } failed)
            {
                LogLegacyBridgeFailed(logger, armed.Count, failed.Message);
            }
            else
            {
                files.SignalJobs();
            }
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

    private async ValueTask<bool> DownloadFromPeersAsync(
        FileObjectRecord item,
        IReadOnlyList<string>? preferredNodes,
        CancellationToken cancellationToken)
    {
        if (files.RefuseReplicatedBlob(item.SizeBytes) is not null)
        {
            return false;
        }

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
                    && Answering(preferred.Node)
                    && await TryDownloadFromPeerAsync(preferred, item, cancellationToken))
                {
                    return true;
                }
            }
        }

        var peers = discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!tried.Add(peers[i].Node) || !Answering(peers[i].Node))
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
            PeerUnreachable => NoteSilent(peer.Node),
            PeerRejected => false,
        };
    }

    private bool Answering(string node) =>
        discovery.IsReachable(node)
        && !(_silentPeers.TryGetValue(node, out var since) && timeProvider.GetElapsedTime(since) < SilentPeerPause);

    private bool NoteSilent(string node)
    {
        _silentPeers[node] = timeProvider.GetTimestamp();
        return false;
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

    [LoggerMessage(EventId = 7137, Level = LogLevel.Warning, Message = "Recording or arming {Count} legacy file bridge jobs failed: {Reason}")]
    private static partial void LogLegacyBridgeFailed(ILogger logger, int count, string reason);
}

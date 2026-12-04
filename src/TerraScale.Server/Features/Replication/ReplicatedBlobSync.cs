using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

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

public readonly record struct VerifiedBlob(long Length, DateTime LastWriteUtc, string Sha256);

public readonly record struct BlobLocation(string ProjectId, string Bucket, string Key, string? Sha256);

public sealed partial class ReplicatedBlobSync(
    DocumentEngine engine,
    FileBlobStore blobs,
    PeerHttpClient client,
    PeerDiscovery discovery,
    ServerConfig serverConfig,
    ILogger<ReplicatedBlobSync> logger)
{
    public const string ObjectsCollection = "objects";
    public const string BucketsCollection = "buckets";
    public const string ProjectsCollection = "projects";

    private const int HealPageSize = 500;

    private readonly string _blobRoot = Path.GetFullPath(Path.Combine(serverConfig.DataDirectory, "files"));
    private readonly BoundedLruCache<VerifiedBlob> _verified = new(16_384);

    public async ValueTask<PendingBlobDeletes> CollectPendingDeletesAsync(
        IReadOnlyList<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        var objects = new List<PendingObjectDelete>();
        var buckets = new List<PendingBucketDelete>();
        var projects = new List<PendingProjectDelete>();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Kind != OpLogKinds.DocumentDelete || entry.DocId is not { } docId)
            {
                continue;
            }

            if (entry.Collection == ProjectsCollection)
            {
                projects.Add(new PendingProjectDelete(entry.OpId, docId));
            }
            else if (entry.Collection == ObjectsCollection
                && await GetSystemDocumentAsync(ObjectsCollection, docId, cancellationToken) is { } objectDoc
                && await ResolveObjectAsync(objectDoc, cancellationToken) is { } location)
            {
                objects.Add(new PendingObjectDelete(entry.OpId, location.ProjectId, location.Bucket, location.Key));
            }
            else if (entry.Collection == BucketsCollection
                && await GetSystemDocumentAsync(BucketsCollection, docId, cancellationToken) is { } bucketDoc
                && TryGetString(bucketDoc, "project_id", out var projectId)
                && TryGetString(bucketDoc, "name", out var bucketName))
            {
                buckets.Add(new PendingBucketDelete(entry.OpId, projectId, bucketName));
            }
        }

        return objects.Count == 0 && buckets.Count == 0 && projects.Count == 0
            ? PendingBlobDeletes.None
            : new PendingBlobDeletes(objects, buckets) { Projects = projects };
    }

    public void ApplyDeletes(PendingBlobDeletes pending, IReadOnlySet<string> appliedOpIds)
    {
        for (var i = 0; i < pending.Objects.Count; i++)
        {
            var item = pending.Objects[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                RunDelete(() => blobs.DeleteObject(item.ProjectId, item.Bucket, item.Key), item.Key);
                _verified.Remove(CacheKey(item.ProjectId, item.Bucket, item.Key));
            }
        }

        for (var i = 0; i < pending.Buckets.Count; i++)
        {
            var item = pending.Buckets[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                RunDelete(() => blobs.DeleteBucket(item.ProjectId, item.Bucket), item.Bucket);
                _verified.RemovePrefix($"{item.ProjectId}/{item.Bucket}/");
            }
        }

        for (var i = 0; i < pending.Projects.Count; i++)
        {
            var item = pending.Projects[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                RunDelete(() => blobs.DeleteProject(item.ProjectId), item.ProjectId);
                _verified.RemovePrefix($"{item.ProjectId}/");
            }
        }
    }

    private void RunDelete(Action delete, string subject)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogDeleteRaced(logger, subject, ex.Message);
        }
    }

    private static string CacheKey(string projectId, string bucket, string key) => $"{projectId}/{bucket}/{key}";

    public async ValueTask<bool> FetchAppliedObjectsAsync(
        IReadOnlyList<OpLogEntry> applied,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        var complete = true;
        for (var i = 0; i < applied.Count; i++)
        {
            var entry = applied[i];
            if (entry.Collection != ObjectsCollection
                || entry.DocId is not { } docId
                || entry.Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert))
            {
                continue;
            }

            if (await GetSystemDocumentAsync(ObjectsCollection, docId, cancellationToken) is not { } objectDoc
                || await ResolveObjectAsync(objectDoc, cancellationToken) is not { } location)
            {
                continue;
            }

            if (await LocalBlobMatchesAsync(location, cancellationToken))
            {
                continue;
            }

            complete &= await DownloadFromPeersAsync(location, [entry.OriginNode, sourcePeerNode], cancellationToken);
        }

        return complete;
    }

    public async ValueTask<bool> HealMissingBlobsAsync(CancellationToken cancellationToken)
    {
        if (discovery.GetPeers().Count == 0)
        {
            return true;
        }

        var complete = true;
        var bucketCache = new Dictionary<string, StoredDocument?>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                ObjectsCollection,
                new QueryRequest(Limit: HealPageSize, Offset: offset),
                cancellationToken);
            var items = page switch
            {
                QueryResponse response => response.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => [],
            };

            for (var i = 0; i < items.Count; i++)
            {
                if (await ResolveObjectAsync(items[i], bucketCache, cancellationToken) is not { } location
                    || await LocalBlobVerifiedAsync(location, cancellationToken))
                {
                    continue;
                }

                complete &= await DownloadFromPeersAsync(location, [], cancellationToken);
            }

            if (items.Count < HealPageSize)
            {
                return complete;
            }

            offset += items.Count;
        }
    }

    private async ValueTask<bool> DownloadFromPeersAsync(
        BlobLocation location,
        IReadOnlyList<string?> preferredNodes,
        CancellationToken cancellationToken)
    {
        var candidates = OrderCandidates(preferredNodes);
        for (var i = 0; i < candidates.Count; i++)
        {
            var downloaded = await client.DownloadBlobAsync(candidates[i], location.ProjectId, location.Bucket, location.Key, cancellationToken);
            var installed = downloaded switch
            {
                BlobDownloaded file => await InstallVerifiedAsync(location, file, cancellationToken),
                BlobNotFound => false,
                BlobIoFailure => false,
                PeerUnreachable => false,
                PeerRejected => false,
            };
            if (installed)
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<bool> InstallVerifiedAsync(BlobLocation location, BlobDownloaded file, CancellationToken cancellationToken)
    {
        try
        {
            if (location.Sha256 is { Length: > 0 } expected && !string.Equals(file.Sha256, expected, StringComparison.OrdinalIgnoreCase))
            {
                LogChecksumMismatch(logger, location.Key, expected, file.Sha256);
                return false;
            }

            await using var source = new FileStream(file.TempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var written = await blobs.WriteAsync(location.ProjectId, location.Bucket, location.Key, source, cancellationToken);
            return written switch
            {
                BlobWritten ok => Remember(location, ok.Sha256),
                BlobInvalidKey => false,
                BlobIoFailure => false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogInstallFailed(logger, location.Key, ex.Message);
            return false;
        }
        finally
        {
            PeerHttpClient.DiscardFile(file.TempPath);
        }
    }

    private bool Remember(BlobLocation location, string sha256)
    {
        if (LocalPath(location) is { } path && Stat(path) is { } stat)
        {
            _verified.Set(CacheKey(location.ProjectId, location.Bucket, location.Key), stat with { Sha256 = sha256 });
        }

        return true;
    }

    private async ValueTask<bool> LocalBlobVerifiedAsync(BlobLocation location, CancellationToken cancellationToken)
    {
        if (location.Sha256 is not { Length: > 0 } expected)
        {
            return LocalBlobExists(location);
        }

        var cacheKey = CacheKey(location.ProjectId, location.Bucket, location.Key);
        if (LocalPath(location) is { } path
            && Stat(path) is { } stat
            && _verified.TryGet(cacheKey, out var known)
            && known.Length == stat.Length
            && known.LastWriteUtc == stat.LastWriteUtc)
        {
            return string.Equals(known.Sha256, expected, StringComparison.OrdinalIgnoreCase);
        }

        var matches = await LocalBlobMatchesAsync(location, cancellationToken);
        if (matches)
        {
            Remember(location, expected);
        }

        return matches;
    }

    private string? LocalPath(BlobLocation location)
    {
        var candidate = Path.GetFullPath(Path.Combine(_blobRoot, location.ProjectId, location.Bucket, location.Key.Replace('\\', '/').TrimStart('/')));
        return candidate.StartsWith(_blobRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? candidate : null;
    }

    private static VerifiedBlob? Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new VerifiedBlob(info.Length, info.LastWriteTimeUtc, string.Empty) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private List<PeerDescriptor> OrderCandidates(IReadOnlyList<string?> preferredNodes)
    {
        var peers = discovery.GetPeers();
        var ordered = new List<PeerDescriptor>(peers.Count);
        for (var i = 0; i < preferredNodes.Count; i++)
        {
            if (preferredNodes[i] is { } node && discovery.Find(node) is { } peer && !ordered.Contains(peer))
            {
                ordered.Add(peer);
            }
        }

        for (var i = 0; i < peers.Count; i++)
        {
            if (!ordered.Contains(peers[i]) && discovery.IsReachable(peers[i].Node))
            {
                ordered.Add(peers[i]);
            }
        }

        return ordered;
    }

    private async ValueTask<bool> LocalBlobMatchesAsync(BlobLocation location, CancellationToken cancellationToken)
    {
        var opened = blobs.OpenRead(location.ProjectId, location.Bucket, location.Key);
        return opened switch
        {
            Stream stream => await HashMatchesAsync(stream, location.Sha256, cancellationToken),
            BlobNotFound => false,
            BlobInvalidKey => true,
            BlobIoFailure => false,
        };
    }

    private bool LocalBlobExists(BlobLocation location)
    {
        var opened = blobs.OpenRead(location.ProjectId, location.Bucket, location.Key);
        return opened switch
        {
            Stream stream => CloseAndReport(stream),
            BlobNotFound => false,
            BlobInvalidKey => true,
            BlobIoFailure => false,
        };
    }

    private static bool CloseAndReport(Stream stream)
    {
        stream.Dispose();
        return true;
    }

    private static async ValueTask<bool> HashMatchesAsync(Stream stream, string? expectedSha256, CancellationToken cancellationToken)
    {
        await using (stream)
        {
            if (expectedSha256 is not { Length: > 0 } expected)
            {
                return true;
            }

            try
            {
                var hash = await SHA256.HashDataAsync(stream, cancellationToken);
                return string.Equals(Convert.ToHexStringLower(hash), expected, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private ValueTask<BlobLocation?> ResolveObjectAsync(StoredDocument objectDoc, CancellationToken cancellationToken) =>
        ResolveObjectAsync(objectDoc, bucketCache: null, cancellationToken);

    private async ValueTask<BlobLocation?> ResolveObjectAsync(
        StoredDocument objectDoc,
        Dictionary<string, StoredDocument?>? bucketCache,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(objectDoc, "bucket_id", out var bucketId) || !TryGetString(objectDoc, "object_key", out var key))
        {
            return null;
        }

        StoredDocument? bucket;
        if (bucketCache is not null && bucketCache.TryGetValue(bucketId, out var cached))
        {
            bucket = cached;
        }
        else
        {
            bucket = await GetSystemDocumentAsync(BucketsCollection, bucketId, cancellationToken);
            bucketCache?[bucketId] = bucket;
        }

        if (bucket is null || !TryGetString(bucket, "project_id", out var projectId) || !TryGetString(bucket, "name", out var bucketName))
        {
            return null;
        }

        var sha = TryGetString(objectDoc, "sha256", out var hash) ? hash : null;
        return new BlobLocation(projectId, bucketName, key, sha);
    }

    private async ValueTask<StoredDocument?> GetSystemDocumentAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, collection, id, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => document,
            CollectionNotFound => null,
            DocumentNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
    }

    private static bool TryGetString(StoredDocument document, string field, out string value)
    {
        if (document.Data.TryGetValue(field, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    [LoggerMessage(EventId = 7130, Level = LogLevel.Warning, Message = "Replicated blob {Key} checksum mismatch (expected {Expected}, received {Actual}); keeping the live copy")]
    private static partial void LogChecksumMismatch(ILogger logger, string key, string expected, string actual);

    [LoggerMessage(EventId = 7131, Level = LogLevel.Warning, Message = "Installing replicated blob {Key} failed: {Reason}")]
    private static partial void LogInstallFailed(ILogger logger, string key, string reason);

    [LoggerMessage(EventId = 7132, Level = LogLevel.Debug, Message = "Replicated blob delete for {Subject} raced with another writer: {Reason}")]
    private static partial void LogDeleteRaced(ILogger logger, string subject, string reason);
}

using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PendingObjectDelete(string OpId, string ProjectId, string Bucket, string Key);

public readonly record struct PendingBucketDelete(string OpId, string ProjectId, string Bucket);

public sealed record PendingBlobDeletes(
    IReadOnlyList<PendingObjectDelete> Objects,
    IReadOnlyList<PendingBucketDelete> Buckets)
{
    public static PendingBlobDeletes None { get; } = new([], []);
}

public readonly record struct BlobLocation(string ProjectId, string Bucket, string Key, string? Sha256);

public sealed class ReplicatedBlobSync(
    DocumentEngine engine,
    FileBlobStore blobs,
    PeerHttpClient client,
    PeerDiscovery discovery)
{
    public const string ObjectsCollection = "objects";
    public const string BucketsCollection = "buckets";

    private const int HealPageSize = 500;

    public async ValueTask<PendingBlobDeletes> CollectPendingDeletesAsync(
        IReadOnlyList<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        var objects = new List<PendingObjectDelete>();
        var buckets = new List<PendingBucketDelete>();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Kind != OpLogKinds.DocumentDelete || entry.DocId is not { } docId)
            {
                continue;
            }

            if (entry.Collection == ObjectsCollection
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

        return objects.Count == 0 && buckets.Count == 0 ? PendingBlobDeletes.None : new PendingBlobDeletes(objects, buckets);
    }

    public void ApplyDeletes(PendingBlobDeletes pending, IReadOnlySet<string> appliedOpIds)
    {
        for (var i = 0; i < pending.Objects.Count; i++)
        {
            var item = pending.Objects[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                blobs.DeleteObject(item.ProjectId, item.Bucket, item.Key);
            }
        }

        for (var i = 0; i < pending.Buckets.Count; i++)
        {
            var item = pending.Buckets[i];
            if (appliedOpIds.Contains(item.OpId))
            {
                blobs.DeleteBucket(item.ProjectId, item.Bucket);
            }
        }
    }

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
                    || LocalBlobExists(location))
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
            var peer = candidates[i];
            var downloaded = await client.DownloadBlobAsync(peer, location.ProjectId, location.Bucket, location.Key, cancellationToken);
            var matched = downloaded switch
            {
                BlobWritten written => location.Sha256 is not { Length: > 0 } expected
                    || string.Equals(written.Sha256, expected, StringComparison.OrdinalIgnoreCase),
                BlobNotFound => false,
                BlobInvalidKey => false,
                BlobIoFailure => false,
                PeerUnreachable => false,
                PeerRejected => false,
            };
            if (matched)
            {
                return true;
            }
        }

        return false;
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

            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return string.Equals(Convert.ToHexStringLower(hash), expected, StringComparison.OrdinalIgnoreCase);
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
}

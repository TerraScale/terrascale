using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private readonly Lock _snapshotBucketsGate = new();
    private readonly Dictionary<string, SnapshotBuckets> _snapshotBuckets = new(StringComparer.Ordinal);

    private void ForgetSnapshotBuckets(string peerNode)
    {
        lock (_snapshotBucketsGate)
        {
            _snapshotBuckets.Remove(peerNode);
        }
    }

    private SnapshotBuckets? SnapshotBucketsOf(string peerNode, bool restart, long nowMs)
    {
        lock (_snapshotBucketsGate)
        {
            if (restart)
            {
                var fresh = new SnapshotBuckets(new Dictionary<string, string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), nowMs);
                _snapshotBuckets[peerNode] = fresh;
                return fresh;
            }

            return _snapshotBuckets.GetValueOrDefault(peerNode);
        }
    }

    private async ValueTask<ReconcileResult> ReconcileBucketsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileSnapshotPageApply page,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (SnapshotBucketsOf(page.PeerNode, page.From.AfterBucketId.Length == 0, nowMs) is not { } tracked)
        {
            return new ReconcileResult(0, []);
        }

        for (var i = 0; i < page.Items.Count; i++)
        {
            var item = page.Items[i];
            var localId = await ResolveBucketIdLockedAsync(conn, tx, item.ProjectId, item.BucketId, SnapshotBucketName(item.PayloadJson), cancellationToken);
            tracked.PeerToLocal[item.BucketId] = localId;
            tracked.Covered.Add(localId);
        }

        if (page.Horizon <= 0 || page.Next.Phase == FileSnapshotPhase.Buckets)
        {
            return new ReconcileResult(0, []);
        }

        var stale = new List<(string Id, string ProjectId, string Name, long Hlc, string Origin)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                $"""
                SELECT b.id, b.project_id, b.name, b.hlc, b.origin_node FROM buckets b
                WHERE b.hlc > 0 AND b.origin_node <> '' AND b.hlc <= @horizon AND NOT {BucketCoveredSql};
                """;
            cmd.Parameters.AddWithValue("@horizon", page.Horizon);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!tracked.Covered.Contains(reader.GetString(0)))
                {
                    stale.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
                }
            }
        }

        if (stale.Count > MaxReconcileDeletesPerPage)
        {
            return new ReconcileResult(0, stale.Select(row => new FileReconcileHold(page.PeerNode, page.CatalogId, row.ProjectId, row.Name, nameof(FileSnapshotPhase.Buckets), 1, nowMs, nowMs)).ToList());
        }

        for (var i = 0; i < stale.Count; i++)
        {
            _ = await DeleteBucketGenerationLockedAsync(conn, tx, stale[i].Id, stale[i].ProjectId, stale[i].Name, stale[i].Hlc, stale[i].Origin, nowMs, cancellationToken);
        }

        return new ReconcileResult(stale.Count, []);
    }

    private async ValueTask<ReconcileResult> ReconcileObjectsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileSnapshotPageApply page,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (page.Horizon <= 0 || SnapshotBucketsOf(page.PeerNode, restart: false, nowMs) is not { } tracked)
        {
            return new ReconcileResult(0, []);
        }

        var listed = new HashSet<(string, string)>();
        for (var i = 0; i < page.Items.Count; i++)
        {
            listed.Add((page.Items[i].BucketId, page.Items[i].ObjectKey ?? string.Empty));
        }

        var closed = page.Next.Phase == page.From.Phase;
        var peerBuckets = tracked.PeerToLocal.Keys
            .Where(id => string.CompareOrdinal(id, page.From.AfterBucketId) >= 0 && (!closed || string.CompareOrdinal(id, page.Next.AfterBucketId) <= 0))
            .Order(StringComparer.Ordinal)
            .ToList();
        var removed = 0;
        var held = new List<FileReconcileHold>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"""
            SELECT o.object_key, o.blob_id, b.project_id, b.name, o.hlc, o.origin_node FROM objects o
            JOIN buckets b ON b.id = o.bucket_id
            WHERE o.bucket_id = @bucketId
              AND (@hasLow = 0 OR o.object_key > @low)
              AND (@hasHigh = 0 OR o.object_key <= @high)
              AND o.hlc > 0 AND o.origin_node <> '' AND o.hlc <= @horizon AND NOT {ObjectCoveredSql};
            """;
        var bucketParam = cmd.Parameters.Add(new SqliteParameter("@bucketId", string.Empty));
        var hasLow = cmd.Parameters.Add(new SqliteParameter("@hasLow", 0));
        var low = cmd.Parameters.Add(new SqliteParameter("@low", string.Empty));
        var hasHigh = cmd.Parameters.Add(new SqliteParameter("@hasHigh", 0));
        var high = cmd.Parameters.Add(new SqliteParameter("@high", string.Empty));
        cmd.Parameters.AddWithValue("@horizon", page.Horizon);
        for (var b = 0; b < peerBuckets.Count; b++)
        {
            var peerBucket = peerBuckets[b];
            var localBucket = tracked.PeerToLocal[peerBucket];
            var atFrom = string.Equals(peerBucket, page.From.AfterBucketId, StringComparison.Ordinal);
            var atTo = closed && string.Equals(peerBucket, page.Next.AfterBucketId, StringComparison.Ordinal);
            bucketParam.Value = localBucket;
            hasLow.Value = atFrom ? 1 : 0;
            low.Value = atFrom ? page.From.AfterKey : string.Empty;
            hasHigh.Value = atTo ? 1 : 0;
            high.Value = atTo ? page.Next.AfterKey : string.Empty;
            var stale = new List<(string Key, string BlobId, string ProjectId, long Hlc, string Origin)>();
            var projectId = string.Empty;
            var bucketName = string.Empty;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (!listed.Contains((peerBucket, reader.GetString(0))))
                    {
                        stale.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(4), reader.GetString(5)));
                        projectId = reader.GetString(2);
                        bucketName = reader.GetString(3);
                    }
                }
            }

            if (stale.Count > MaxReconcileDeletesPerPage)
            {
                held.Add(new FileReconcileHold(page.PeerNode, page.CatalogId, projectId, bucketName, nameof(FileSnapshotPhase.Objects), stale.Count, nowMs, nowMs));
                continue;
            }

            var enqueueRemoteDelete = ShouldEnqueueRemoteDelete(page.PeerNode);
            for (var i = 0; i < stale.Count; i++)
            {
                await UpsertObjectTombstoneLockedAsync(conn, tx, localBucket, stale[i].ProjectId, stale[i].Key, stale[i].Hlc, stale[i].Origin, nowMs, cancellationToken);
                await DeleteObjectRowLockedAsync(conn, tx, localBucket, stale[i].Key, cancellationToken);
                _ = await DecrementBlobAndQueueDeleteAsync(
                    conn,
                    tx,
                    stale[i].BlobId,
                    1,
                    nowMs,
                    cancellationToken,
                    enqueueRemoteDelete: enqueueRemoteDelete);
            }

            removed += stale.Count;
        }

        return new ReconcileResult(removed, held);
    }

    private static string? SnapshotBucketName(string? payloadJson)
    {
        if (!TryParseJson(payloadJson, out var doc, out _))
        {
            return null;
        }

        using (doc)
        {
            return ReadJsonString(doc.RootElement, "name");
        }
    }

    private sealed record SnapshotBuckets(Dictionary<string, string> PeerToLocal, HashSet<string> Covered, long StartedAtMs);
}

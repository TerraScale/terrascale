using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string PurgeJobPrefix = "purge-bucket:";
    private const int PurgeBatchRows = 1_000;

    private const string ObjectGenerationCoveredSql = "(o.gen_hlc < bt.hlc OR (o.gen_hlc = bt.hlc AND o.gen_origin <= bt.origin_node))";

    private const string ObjectCoveredSql =
        "(EXISTS (SELECT 1 FROM bucket_tombstones bt WHERE bt.bucket_id = o.bucket_id AND " + ObjectGenerationCoveredSql + ")"
        + " OR EXISTS (SELECT 1 FROM buckets ob JOIN bucket_tombstones bt ON bt.project_id = ob.project_id AND bt.bucket_name = ob.name"
        + " WHERE ob.id = o.bucket_id AND bt.bucket_name <> '' AND " + ObjectGenerationCoveredSql + "))";

    private const string CoveringBucketOriginSql =
        "COALESCE("
        + "(SELECT bt.origin_node FROM bucket_tombstones bt WHERE bt.bucket_id = o.bucket_id AND " + ObjectGenerationCoveredSql + " ORDER BY bt.hlc DESC, bt.origin_node DESC LIMIT 1),"
        + "(SELECT bt.origin_node FROM buckets ob JOIN bucket_tombstones bt ON bt.project_id = ob.project_id AND bt.bucket_name = ob.name WHERE ob.id = o.bucket_id AND bt.bucket_name <> '' AND " + ObjectGenerationCoveredSql + " ORDER BY bt.hlc DESC, bt.origin_node DESC LIMIT 1),"
        + "'')";

    private const string BucketCoveredSql =
        "EXISTS (SELECT 1 FROM bucket_tombstones bt WHERE (bt.bucket_id = b.id OR (bt.bucket_name <> '' AND bt.project_id = b.project_id AND bt.bucket_name = b.name))"
        + " AND (b.hlc < bt.hlc OR (b.hlc = bt.hlc AND b.origin_node <= bt.origin_node)))";

    public async ValueTask<CatalogPurgeBatchOutcome> PurgeBucketBatchAsync(string bucketId, CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var outcome = await _db.WriteAsync<PurgeBatchStepOutcome>(
            async (conn, tx, ct) =>
            {
                ClearPendingCacheFileDeletes();
                try
                {
                    var victims = new List<(string Key, string BlobId, string OriginNode)>();
                    await using (var listCmd = conn.CreateCommand())
                    {
                        listCmd.Transaction = tx;
                        listCmd.CommandText = $"SELECT o.object_key, o.blob_id, {CoveringBucketOriginSql} FROM objects o WHERE o.bucket_id = @bucketId AND {ObjectCoveredSql} LIMIT @batch;";
                        listCmd.Parameters.AddWithValue("@bucketId", bucketId);
                        listCmd.Parameters.AddWithValue("@batch", PurgeBatchRows);
                        await using var reader = await listCmd.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            victims.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                        }
                    }

                    var blobRefs = new Dictionary<string, (int Count, bool EnqueueRemoteDelete)>(StringComparer.Ordinal);
                    await using (var deleteCmd = conn.CreateCommand())
                    {
                        deleteCmd.Transaction = tx;
                        deleteCmd.CommandText = "DELETE FROM objects WHERE bucket_id = @bucketId AND object_key = @key;";
                        deleteCmd.Parameters.AddWithValue("@bucketId", bucketId);
                        var keyParam = deleteCmd.Parameters.Add(new SqliteParameter("@key", string.Empty));
                        for (var i = 0; i < victims.Count; i++)
                        {
                            keyParam.Value = victims[i].Key;
                            await deleteCmd.ExecuteNonQueryAsync(ct);
                            var entry = blobRefs.GetValueOrDefault(victims[i].BlobId);
                            blobRefs[victims[i].BlobId] = (
                                entry.Count + 1,
                                entry.EnqueueRemoteDelete || ShouldEnqueueRemoteDelete(victims[i].OriginNode));
                        }
                    }

                    var queued = false;
                    foreach (var (blobId, info) in blobRefs)
                    {
                        queued |= await DecrementBlobAndQueueDeleteAsync(
                            conn,
                            tx,
                            blobId,
                            info.Count,
                            nowMs,
                            ct,
                            enqueueRemoteDelete: info.EnqueueRemoteDelete);
                    }

                    int tombstonesDeleted;
                    await using (var tombstoneCmd = conn.CreateCommand())
                    {
                        tombstoneCmd.Transaction = tx;
                        tombstoneCmd.CommandText =
                            """
                            DELETE FROM object_tombstones WHERE (bucket_id, object_key) IN (
                                SELECT t.bucket_id, t.object_key FROM object_tombstones t
                                JOIN bucket_tombstones bt ON bt.bucket_id = t.bucket_id
                                WHERE t.bucket_id = @bucketId AND (t.hlc < bt.hlc OR (t.hlc = bt.hlc AND t.origin_node <= bt.origin_node))
                                LIMIT @batch);
                            """;
                        tombstoneCmd.Parameters.AddWithValue("@bucketId", bucketId);
                        tombstoneCmd.Parameters.AddWithValue("@batch", PurgeBatchRows);
                        tombstonesDeleted = await tombstoneCmd.ExecuteNonQueryAsync(ct);
                    }

                    var more = victims.Count >= PurgeBatchRows || tombstonesDeleted >= PurgeBatchRows;
                    if (!more)
                    {
                        await using var finishCmd = conn.CreateCommand();
                        finishCmd.Transaction = tx;
                        finishCmd.CommandText =
                            $"""
                            DELETE FROM buckets WHERE id = @bucketId AND EXISTS (
                                SELECT 1 FROM buckets b WHERE b.id = @bucketId AND {BucketCoveredSql});
                            DELETE FROM storage_jobs WHERE job_id = @jobId;
                            """;
                        finishCmd.Parameters.AddWithValue("@bucketId", bucketId);
                        finishCmd.Parameters.AddWithValue("@jobId", PurgeJobPrefix + bucketId);
                        await finishCmd.ExecuteNonQueryAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    ClearCatalogCachesLocked();
                    return new PurgeBatchStep(more, queued);
                }
                finally
                {
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => new FileCatalogStorageError($"Failed to purge deleted objects of bucket '{bucketId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        if (outcome is PurgeBatchStep { Queued: true })
        {
            NotifyJobsEnqueued();
        }

        return outcome switch
        {
            PurgeBatchStep step => new PurgeBatchProgress(step.More),
            FileCatalogStorageError failure => failure,
        };
    }

    private async ValueTask<bool> DeleteBucketGenerationLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string? bucketName,
        long hlc,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var name = bucketName is { Length: > 0 } ? bucketName : await ReadBucketNameLockedAsync(conn, tx, bucketId, cancellationToken);
        var own = await ReadBucketTombstoneLockedAsync(conn, tx, bucketId, projectId, null, cancellationToken);
        if (Covers(own, hlc, originNode))
        {
            if (name.Length == 0 || Covers(await ReadNamedBucketTombstoneLockedAsync(conn, tx, projectId, name, cancellationToken), own.Hlc, own.OriginNode))
            {
                return false;
            }

            (hlc, originNode) = (own.Hlc, own.OriginNode);
        }

        var purgeIds = new List<string> { bucketId };
        var rows = await ListBucketRowsLockedAsync(conn, tx, bucketId, projectId, name, cancellationToken);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (Covers(await ReadBucketTombstoneLockedAsync(conn, tx, row.Id, projectId, name, cancellationToken), row.Hlc, row.OriginNode))
            {
                continue;
            }

            if (CompareVersion(row.Hlc, row.OriginNode, hlc, originNode) <= 0)
            {
                await RetireBucketRowLockedAsync(conn, tx, row.Id, nowMs, cancellationToken);
            }
            else
            {
                await SubtractNewlyCoveredLockedAsync(conn, tx, row.Id, hlc, originNode, cancellationToken);
            }

            if (!purgeIds.Contains(row.Id, StringComparer.Ordinal))
            {
                purgeIds.Add(row.Id);
            }
        }

        await UpsertBucketTombstoneLockedAsync(conn, tx, bucketId, projectId, name, hlc, originNode, nowMs, cancellationToken);
        await using var jobCmd = conn.CreateCommand();
        jobCmd.Transaction = tx;
        jobCmd.CommandText =
            """
            INSERT OR IGNORE INTO storage_jobs (job_id, kind, target_key, payload, attempts, next_attempt_ms, last_error)
            VALUES (@jobId, @kind, @bucketId, @bucketId, 0, @nowMs, NULL);
            """;
        var jobId = jobCmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
        jobCmd.Parameters.AddWithValue("@kind", (int)StorageJobKind.PurgeBucket);
        var jobBucket = jobCmd.Parameters.Add(new SqliteParameter("@bucketId", string.Empty));
        jobCmd.Parameters.AddWithValue("@nowMs", nowMs);
        for (var i = 0; i < purgeIds.Count; i++)
        {
            jobId.Value = PurgeJobPrefix + purgeIds[i];
            jobBucket.Value = purgeIds[i];
            await jobCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }

    private static async ValueTask<string> ReadBucketNameLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE((SELECT name FROM buckets WHERE id = @id), (SELECT bucket_name FROM bucket_tombstones WHERE bucket_id = @id), '');";
        cmd.Parameters.AddWithValue("@id", bucketId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string ?? string.Empty;
    }

    private static async ValueTask<RowVersion> ReadNamedBucketTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        string bucketName,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_name <> '' AND project_id = @projectId AND bucket_name = @name ORDER BY hlc DESC, origin_node DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@name", bucketName);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RowVersion(true, reader.GetInt64(0), reader.GetString(1))
            : default;
    }

    private static async ValueTask<(int Count, string Bucket, string SampleKey, string SampleOrigin)> CountPostDeleteCoveredObjectsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string? bucketName,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        var name = bucketName is { Length: > 0 } ? bucketName : await ReadBucketNameLockedAsync(conn, tx, bucketId, cancellationToken);
        var rows = await ListBucketRowsLockedAsync(conn, tx, bucketId, projectId, name, cancellationToken);
        if (rows.Count == 0)
        {
            return (0, string.Empty, string.Empty, string.Empty);
        }

        var total = 0;
        var sampleKey = string.Empty;
        var sampleOrigin = string.Empty;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"""
            SELECT COUNT(*), MIN(o.object_key), MIN(o.origin_node)
            FROM objects o
            WHERE o.bucket_id = @bucketId
              AND (o.gen_hlc < @hlc OR (o.gen_hlc = @hlc AND o.gen_origin <= @origin))
              AND (o.hlc > @hlc OR (o.hlc = @hlc AND o.origin_node > @origin))
              AND NOT {ObjectCoveredSql};
            """;
        var idParam = cmd.Parameters.Add(new SqliteParameter("@bucketId", string.Empty));
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@origin", originNode);
        for (var i = 0; i < rows.Count; i++)
        {
            idParam.Value = rows[i].Id;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var count = reader.GetInt32(0);
                if (count > 0)
                {
                    total += count;
                    if (sampleKey.Length == 0 && !reader.IsDBNull(1))
                    {
                        sampleKey = reader.GetString(1);
                        sampleOrigin = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    }
                }
            }
        }

        return (total, name.Length > 0 ? name : bucketId, sampleKey, sampleOrigin);
    }

    private static async ValueTask<List<(string Id, long Hlc, string OriginNode)>> ListBucketRowsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string? bucketName,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, hlc, origin_node FROM buckets WHERE id = @id OR (@name <> '' AND project_id = @projectId AND name = @name);";
        cmd.Parameters.AddWithValue("@id", bucketId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@name", bucketName ?? string.Empty);
        var rows = new List<(string Id, long Hlc, string OriginNode)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        return rows;
    }

    private async ValueTask RetireBucketRowLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var multiparts = new List<(string StorageKey, string S3UploadId)>();
        await using (var mpCmd = conn.CreateCommand())
        {
            mpCmd.Transaction = tx;
            mpCmd.CommandText = "SELECT storage_key, s3_upload_id FROM multipart_uploads WHERE bucket_id = @bucketId;";
            mpCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await using var reader = await mpCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                multiparts.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        for (var i = 0; i < multiparts.Count; i++)
        {
            await EnqueueJobLockedAsync(conn, tx, StorageJobKind.AbortMultipart, multiparts[i].StorageKey, multiparts[i].S3UploadId, nowMs, cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            UPDATE project_storage_stats
            SET bucket_count = MAX(0, bucket_count - 1),
                object_count = MAX(0, object_count - (SELECT object_count FROM buckets WHERE id = @bucketId)),
                total_bytes = MAX(0, total_bytes - (SELECT total_bytes FROM buckets WHERE id = @bucketId))
            WHERE project_id = (SELECT project_id FROM buckets WHERE id = @bucketId);
            UPDATE buckets SET object_count = 0, total_bytes = 0 WHERE id = @bucketId;
            DELETE FROM multipart_uploads WHERE bucket_id = @bucketId;
            """;
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask SubtractNewlyCoveredLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"""
            WITH gone AS (
                SELECT COUNT(*) AS n, COALESCE(SUM(o.size_bytes), 0) AS bytes FROM objects o
                WHERE o.bucket_id = @bucketId
                  AND (o.gen_hlc < @hlc OR (o.gen_hlc = @hlc AND o.gen_origin <= @origin))
                  AND NOT {ObjectCoveredSql})
            UPDATE project_storage_stats
            SET object_count = MAX(0, object_count - (SELECT n FROM gone)),
                total_bytes = MAX(0, total_bytes - (SELECT bytes FROM gone))
            WHERE project_id = (SELECT project_id FROM buckets WHERE id = @bucketId);
            WITH gone AS (
                SELECT COUNT(*) AS n, COALESCE(SUM(o.size_bytes), 0) AS bytes FROM objects o
                WHERE o.bucket_id = @bucketId
                  AND (o.gen_hlc < @hlc OR (o.gen_hlc = @hlc AND o.gen_origin <= @origin))
                  AND NOT {ObjectCoveredSql})
            UPDATE buckets
            SET object_count = MAX(0, object_count - (SELECT n FROM gone)),
                total_bytes = MAX(0, total_bytes - (SELECT bytes FROM gone))
            WHERE id = @bucketId;
            """;
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@origin", originNode);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask PurgeCoveredObjectLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string objectKey,
        long nowMs,
        CancellationToken cancellationToken)
    {
        string? blobId = null;
        var coveringOrigin = string.Empty;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT o.blob_id, {CoveringBucketOriginSql} FROM objects o WHERE o.bucket_id = @bucketId AND o.object_key = @key AND {ObjectCoveredSql} LIMIT 1;";
            cmd.Parameters.AddWithValue("@bucketId", bucketId);
            cmd.Parameters.AddWithValue("@key", objectKey);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                blobId = reader.GetString(0);
                coveringOrigin = reader.GetString(1);
            }
        }

        if (blobId is null)
        {
            return;
        }

        await DeleteObjectRowLockedAsync(conn, tx, bucketId, objectKey, cancellationToken);
        _ = await DecrementBlobAndQueueDeleteAsync(
            conn,
            tx,
            blobId,
            1,
            nowMs,
            cancellationToken,
            enqueueRemoteDelete: ShouldEnqueueRemoteDelete(coveringOrigin));
    }
}

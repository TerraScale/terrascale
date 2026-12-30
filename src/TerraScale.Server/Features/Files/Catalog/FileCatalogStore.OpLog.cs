using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int MaxOpLogBatchLimit = 10_000;
    private const int HlcLogicalBits = 16;
    private const string LegacyOriginPrefix = "legacy:";

    private int _horizonSkips;
    private int _coverageDrops;
    private string? _coverageDropSample;

    public ValueTask<CatalogOpLogPageOutcome> ReadOpLogHeadAsync(CancellationToken cancellationToken) =>
        ListOpLogPageAsync(long.MaxValue, 1, olderFormatCaller: false, cancellationToken);

    public ValueTask<CatalogOpLogPageOutcome> ListOpLogPageAsync(
        long afterSeq,
        int limit,
        bool olderFormatCaller,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxOpLogBatchLimit);
        var catalogId = CatalogId;
        var snapshotClock = _clock.Current();
        var writeInFlight = _db.HasWriteInFlight;
        return _db.ReadAsync<CatalogOpLogPageOutcome>(
            async (conn, ct) =>
            {
                await using var tx = conn.BeginTransaction(deferred: true);
                long headSeq;
                long headHlc;
                long? minSeq;
                long? afterSeqHlc;
                await using (var boundsCmd = conn.CreateCommand())
                {
                    boundsCmd.Transaction = tx;
                    boundsCmd.CommandText =
                        """
                        SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'file_oplog'), 0),
                               (SELECT MIN(seq) FROM file_oplog),
                               (SELECT hlc FROM file_oplog WHERE seq = @afterSeq);
                        """;
                    boundsCmd.Parameters.AddWithValue("@afterSeq", afterSeq);
                    await using var reader = await boundsCmd.ExecuteReaderAsync(ct);
                    await reader.ReadAsync(ct);
                    headSeq = reader.GetInt64(0);
                    minSeq = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                    afterSeqHlc = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                }

                await using (var headCmd = conn.CreateCommand())
                {
                    headCmd.Transaction = tx;
                    headCmd.CommandText = "SELECT hlc FROM file_oplog WHERE seq = @headSeq;";
                    headCmd.Parameters.AddWithValue("@headSeq", headSeq);
                    headHlc = await headCmd.ExecuteScalarAsync(ct) is long value ? value : 0L;
                }

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    $"""
                     SELECT seq, hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json
                     FROM file_oplog
                     WHERE seq > @afterSeq {(olderFormatCaller ? string.Empty : "AND catalog_format = @format")}
                     ORDER BY seq ASC
                     LIMIT @limit;
                     """;
                cmd.Parameters.AddWithValue("@format", CurrentCatalogFormat);
                cmd.Parameters.AddWithValue("@afterSeq", afterSeq);
                cmd.Parameters.AddWithValue("@limit", effectiveLimit);
                var items = await ReadOpLogRecordsAsync(cmd, ct);
                var clockHlc = writeInFlight ? headHlc : Math.Max(headHlc, snapshotClock);
                return new FileOpLogPage(catalogId, headSeq, headHlc, minSeq ?? headSeq + 1, afterSeqHlc, clockHlc, items);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogOpLogAuthorsOutcome> ReadOpLogAuthorsAsync(long afterSeq, CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogOpLogAuthorsOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT origin_node, MAX(seq) FROM file_oplog WHERE seq > @afterSeq GROUP BY origin_node;";
                cmd.Parameters.AddWithValue("@afterSeq", afterSeq);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                var authors = new List<FileOpLogAuthor>();
                while (await reader.ReadAsync(ct))
                {
                    authors.Add(new FileOpLogAuthor(reader.GetString(0), reader.GetInt64(1)));
                }

                return authors;
            },
            error => new FileCatalogStorageError($"Failed to read the authors of the file op log: {error}"),
            cancellationToken);

    public ValueTask<CatalogRemoteApplyOutcome> ApplyRemoteOpsAsync(
        IReadOnlyList<FileOpLogRecord> ops,
        FilePeerCursorAdvance? advance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ops);
        return _db.WriteAsync<CatalogRemoteApplyOutcome>(
            async (conn, tx, ct) =>
            {
                ClearPendingCacheFileDeletes();
                try
                {
                    var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                    var relayed = await ApplyAndRelayLockedAsync(conn, tx, ops, nowMs, ct);
                    var verdict = RelayVerdict(relayed);
                    if (verdict is not bool)
                    {
                        await tx.RollbackAsync(ct);
                        return verdict;
                    }

                    if (advance is { } moved)
                    {
                        await WritePeerCursorLockedAsync(conn, tx, moved, nowMs, ct);
                    }

                    await tx.CommitAsync(ct);
                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    if (ops.Count > 0)
                    {
                        ClearCatalogCachesLocked();
                    }

                    if (advance is { CaughtUpHlc: not null } caughtUp)
                    {
                        NotePeerSynced(caughtUp.PeerNode);
                    }

                    NotifyRemoteApplied();
                    return true;
                }
                finally
                {
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => new FileCatalogStorageError($"Failed to apply remote file ops: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> ApplyLegacyDeletesAsync(
        IReadOnlyList<LegacyFileDelete> deletes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deletes);
        if (deletes.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                ClearPendingCacheFileDeletes();
                try
                {
                    var legacyRows = new List<FileOpLogRecord>(deletes.Count);
                    for (var i = 0; i < deletes.Count; i++)
                    {
                        var item = deletes[i];
                        var bucketId = await ResolveBucketIdLockedAsync(conn, tx, item.ProjectId, string.Empty, item.BucketName, ct);
                        if (bucketId.Length == 0)
                        {
                            continue;
                        }

                        var op = new FileOpLogRecord(
                            0,
                            item.Hlc,
                            LegacyOriginPrefix + item.OriginNode,
                            item.ObjectKey is null ? FileOpKind.BucketDelete : FileOpKind.ObjectDelete,
                            item.ProjectId,
                            bucketId,
                            item.ObjectKey,
                            null,
                            null,
                            SerializeBucketNamePayload(item.BucketName));
                        if (await HoldsLegacyVersionLockedAsync(conn, tx, op, ct))
                        {
                            legacyRows.Add(op);
                        }
                    }

                    var relayed = await ApplyAndRelayLockedAsync(conn, tx, legacyRows, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ct);
                    if (RelayResult(relayed) is FileCatalogStorageError failure)
                    {
                        await tx.RollbackAsync(ct);
                        return failure;
                    }

                    await tx.CommitAsync(ct);
                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    if (legacyRows.Count > 0)
                    {
                        ClearCatalogCachesLocked();
                    }

                    return true;
                }
                finally
                {
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => new FileCatalogStorageError($"Failed to apply legacy file deletes: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask<bool> HoldsLegacyVersionLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        CancellationToken cancellationToken)
    {
        if (op.ObjectKey is { } objectKey)
        {
            var existing = await ReadExistingObjectLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
            return existing.BlobId is null || existing.OriginNode.StartsWith(LegacyOriginPrefix, StringComparison.Ordinal);
        }

        var bucket = await ReadBucketVersionLockedAsync(conn, tx, op.BucketId, cancellationToken);
        return !bucket.Found || bucket.OriginNode.StartsWith(LegacyOriginPrefix, StringComparison.Ordinal);
    }

    private async ValueTask<RemoteApplyOutcome> ApplyAndRelayLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<FileOpLogRecord> ops,
        long nowMs,
        CancellationToken cancellationToken)
    {
        _horizonSkips = 0;
        _coverageDrops = 0;
        _coverageDropSample = null;
        var outcome = await ApplyAndRelayOpsLockedAsync(conn, tx, ops, nowMs, cancellationToken);
        if (_horizonSkips > 0)
        {
            LogHorizonSkips(_logger, _horizonSkips, _tombstoneHorizon);
        }

        if (outcome is RemoteApplied && _coverageDrops > 0)
        {
            LogBucketCoverageDrops(_logger, _coverageDrops, _coverageDropSample ?? string.Empty);
        }

        return outcome;
    }

    private void NoteBucketCoverageDrop(string projectId, string bucket, string key, string originNode, int count = 1)
    {
        if (_importBlobs is not null || count <= 0)
        {
            return;
        }

        _coverageDrops += count;
        _coverageDropSample ??= $"{projectId}/{bucket}/{key} from {originNode}";
    }

    private static CatalogRemoteApplyOutcome RelayVerdict(RemoteApplyOutcome relayed) =>
        relayed switch
        {
            RemoteApplied => true,
            RemoteSkipped => true,
            RemoteOlderFormat older => new FileOpOlderFormat(older.Reason),
            RemoteApplyFailed failed => new FileOpRejected(failed.Reason),
        };

    private static CatalogUnitOutcome RelayResult(RemoteApplyOutcome relayed) =>
        relayed switch
        {
            RemoteApplied => true,
            RemoteSkipped => true,
            RemoteOlderFormat older => new FileCatalogStorageError(older.Reason),
            RemoteApplyFailed failed => new FileCatalogStorageError(failed.Reason),
        };

    private async ValueTask<RemoteApplyOutcome> ApplyAndRelayOpsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<FileOpLogRecord> ops,
        long nowMs,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            _ = _clock.Observe(op.Hlc);
            if (await IsKnownOpLockedAsync(conn, tx, op, cancellationToken))
            {
                continue;
            }

            var applied = await ApplyOpLockedAsync(conn, tx, op, nowMs, cancellationToken);
            var where = $"File op {op.Kind} {op.ProjectId}/{op.BucketId}/{op.ObjectKey} from {op.OriginNode} at {op.Hlc}";
            RemoteApplyOutcome? refused = applied switch
            {
                RemoteApplied => null,
                RemoteSkipped => null,
                RemoteOlderFormat older => new RemoteOlderFormat($"{where}: {older.Reason}"),
                RemoteApplyFailed failed => new RemoteApplyFailed($"{where}: {failed.Reason}"),
            };
            if (refused is { } stop)
            {
                return stop;
            }

            var relay = applied switch
            {
                RemoteApplied => true,
                RemoteSkipped => false,
                RemoteOlderFormat => false,
                RemoteApplyFailed => false,
            };
            if (relay)
            {
                _appliedOps++;
                await AppendOpLogAsync(
                    conn,
                    tx,
                    op.Hlc,
                    op.OriginNode,
                    op.Kind,
                    op.ProjectId,
                    op.BucketId,
                    op.ObjectKey,
                    op.BlobId,
                    op.StorageKey,
                    op.Kind == FileOpKind.BucketDelete ? await NamedBucketDeletePayloadLockedAsync(conn, tx, op, cancellationToken) : op.PayloadJson,
                    cancellationToken);
            }
        }

        return new RemoteApplied();
    }

    private static async ValueTask<string?> NamedBucketDeletePayloadLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            SELECT CASE
                WHEN COALESCE(CASE WHEN json_valid(@payload) THEN json_type(@payload, '$.bucketName') END, '') = 'text' THEN @payload
                ELSE COALESCE((SELECT json_object('bucketName', bucket_name) FROM bucket_tombstones WHERE bucket_id = @bucketId AND bucket_name <> ''), @payload)
            END;
            """;
        cmd.Parameters.AddWithValue("@payload", (object?)op.PayloadJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@bucketId", op.BucketId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async ValueTask<bool> IsKnownOpLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        CancellationToken cancellationToken)
    {
        await using var dupCmd = conn.CreateCommand();
        dupCmd.Transaction = tx;
        dupCmd.CommandText =
            """
            SELECT 1 FROM file_oplog
            WHERE origin_node = @originNode AND hlc = @hlc
                AND (@kind <> @bucketDelete
                    OR COALESCE(CASE WHEN json_valid(@payload) THEN json_type(@payload, '$.bucketName') END, '') <> 'text'
                    OR COALESCE(CASE WHEN json_valid(payload_json) THEN json_type(payload_json, '$.bucketName') END, '') = 'text')
            LIMIT 1;
            """;
        dupCmd.Parameters.AddWithValue("@originNode", op.OriginNode);
        dupCmd.Parameters.AddWithValue("@hlc", op.Hlc);
        dupCmd.Parameters.AddWithValue("@kind", (int)op.Kind);
        dupCmd.Parameters.AddWithValue("@bucketDelete", (int)FileOpKind.BucketDelete);
        dupCmd.Parameters.AddWithValue("@payload", (object?)op.PayloadJson ?? DBNull.Value);
        return await dupCmd.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }

    private async ValueTask<RemoteApplyOutcome> ApplyOpLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (op.OriginNode.Length == 0 || op.Hlc <= 0)
        {
            return new RemoteOlderFormat("The operation has no version.");
        }

        return op.Kind switch
        {
            FileOpKind.BucketPut => await ApplyBucketPutLockedAsync(conn, tx, op, nowMs, cancellationToken),
            FileOpKind.BucketDelete => await ApplyBucketDeleteLockedAsync(conn, tx, op, nowMs, cancellationToken),
            FileOpKind.ObjectPut => await ApplyObjectPutLockedAsync(conn, tx, op, nowMs, cancellationToken),
            FileOpKind.ObjectDelete => await ApplyObjectDeleteLockedAsync(conn, tx, op, nowMs, cancellationToken),
            FileOpKind.ProjectPurge => await ApplyProjectPurgeLockedAsync(conn, tx, op, nowMs, cancellationToken),
            _ => new RemoteApplyFailed($"Unsupported file op kind {(int)op.Kind}."),
        };
    }

    private static async ValueTask<List<FileOpLogRecord>> ReadOpLogRecordsAsync(
        SqliteCommand cmd,
        CancellationToken cancellationToken)
    {
        var items = new List<FileOpLogRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new FileOpLogRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                (FileOpKind)reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return items;
    }

    private static int CompareVersion(long leftHlc, string leftOriginNode, long rightHlc, string rightOriginNode)
    {
        var cmp = leftHlc.CompareTo(rightHlc);
        return cmp != 0 ? cmp : string.CompareOrdinal(leftOriginNode, rightOriginNode);
    }

    private static bool Covers(RowVersion marker, long hlc, string originNode) =>
        marker.Found && CompareVersion(hlc, originNode, marker.Hlc, marker.OriginNode) <= 0;

    private static async ValueTask<RowVersion> ReadVersionLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sql,
        string first,
        string? second,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@a", first);
        if (second is not null)
        {
            cmd.Parameters.AddWithValue("@b", second);
        }

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RowVersion(true, reader.GetInt64(0), reader.GetString(1))
            : default;
    }

    private static ValueTask<RowVersion> ReadBucketVersionLockedAsync(SqliteConnection conn, SqliteTransaction tx, string bucketId, CancellationToken cancellationToken) =>
        ReadVersionLockedAsync(conn, tx, "SELECT hlc, origin_node FROM buckets WHERE id = @a LIMIT 1;", bucketId, null, cancellationToken);

    private static async ValueTask<RowVersion> ReadBucketTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string? bucketName,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (bucketName is { Length: > 0 } name)
        {
            cmd.CommandText =
                """
                SELECT hlc, origin_node FROM (
                    SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_id = @id
                    UNION ALL
                    SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_name <> '' AND project_id = @projectId AND bucket_name = @name
                )
                ORDER BY hlc DESC, origin_node DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@name", name);
        }
        else
        {
            cmd.CommandText = "SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_id = @id LIMIT 1;";
        }

        cmd.Parameters.AddWithValue("@id", bucketId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RowVersion(true, reader.GetInt64(0), reader.GetString(1))
            : default;
    }

    private static ValueTask<RowVersion> ReadProjectTombstoneLockedAsync(SqliteConnection conn, SqliteTransaction tx, string projectId, CancellationToken cancellationToken) =>
        ReadVersionLockedAsync(conn, tx, "SELECT hlc, origin_node FROM project_tombstones WHERE project_id = @a LIMIT 1;", projectId, null, cancellationToken);

    private static ValueTask<RowVersion> ReadObjectTombstoneLockedAsync(SqliteConnection conn, SqliteTransaction tx, string bucketId, string objectKey, CancellationToken cancellationToken) =>
        ReadVersionLockedAsync(conn, tx, "SELECT hlc, origin_node FROM object_tombstones WHERE bucket_id = @a AND object_key = @b LIMIT 1;", bucketId, objectKey, cancellationToken);

    private static string? ReadJsonString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool ReadJsonBool(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.True;

    private static long? ReadJsonLong(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : null;

    private readonly record struct RowVersion(bool Found, long Hlc, string OriginNode);

    [LoggerMessage(EventId = 4192, Level = LogLevel.Information, Message = "Skipped {Count} file ops at or below the tombstone horizon {Horizon}: they have no local row and no tombstone")]
    private static partial void LogHorizonSkips(ILogger logger, int count, long horizon);

    [LoggerMessage(EventId = 4199, Level = LogLevel.Warning, Message = "Dropped {Count} acknowledged file write(s) covered by a bucket or project delete during replication (sample: {Sample})")]
    private static partial void LogBucketCoverageDrops(ILogger logger, int count, string sample);
}

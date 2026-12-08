using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int CurrentCatalogFormat = 1;
    private const string OlderFormatWatermarkMetaKey = "older_format_adopted_seq";

    private const string BaseShapedSql =
        """
        SELECT EXISTS (SELECT 1 FROM file_oplog WHERE catalog_format = 0 AND seq > @watermark)
            OR EXISTS (SELECT 1 FROM buckets WHERE hlc = 0 OR origin_node = '')
            OR EXISTS (SELECT 1 FROM objects WHERE hlc = 0 OR origin_node = '' OR gen_hlc = 0 OR gen_origin = '');
        """;

    private async ValueTask<BaseFormatAdoptOutcome> AdoptBaseFormatAsync(CancellationToken cancellationToken)
    {
        var read = await ReadBaseFormatPlanAsync(cancellationToken);
        var plan = read switch
        {
            BaseFormatPlan found => found,
            BaseFormatAbsent => null,
            FileCatalogStorageError => null,
        };
        if (plan is null)
        {
            return read switch
            {
                BaseFormatPlan => new BaseFormatAbsent(),
                BaseFormatAbsent absent => absent,
                FileCatalogStorageError failure => failure,
            };
        }

        var versions = new Dictionary<string, (long Hlc, string Origin)>(plan.Unversioned.Count, StringComparer.Ordinal);
        for (var i = 0; i < plan.Unversioned.Count; i++)
        {
            var bucket = plan.Unversioned[i];
            if (plan.BucketPuts.TryGetValue(bucket.Id, out var put))
            {
                versions[bucket.Id] = put;
                continue;
            }

            var legacy = await ReadLegacyDocumentAsync(LegacyBucketsCollection, bucket.Id, cancellationToken);
            if (legacy is FileCatalogStorageError legacyFailure)
            {
                return new FileCatalogStorageError($"Failed to read the legacy document of bucket '{bucket.Id}': {legacyFailure.Message}");
            }

            var origin = legacy switch
            {
                StoredDocument => LegacyOriginPrefix + bucket.Id,
                FileCatalogNotFound => _nodeId,
                FileCatalogStorageError => _nodeId,
            };
            versions[bucket.Id] = (LegacyHlc(bucket.CreatedAtMs), origin);
        }

        var newCatalogId = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        var failedDeletes = new List<(BaseDeleteOp Op, string Reason)>();
        var adopted = await _db.WriteAsync<BaseFormatAdoptOutcome>(
            async (conn, tx, ct) =>
            {
                var done = await AdoptBaseFormatLockedAsync(conn, tx, plan, versions, newCatalogId, failedDeletes, ct);
                await tx.CommitAsync(ct);
                return done;
            },
            ex => new FileCatalogStorageError($"Failed to adopt the base-format file catalog: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        var committed = adopted switch
        {
            BaseFormatAdopted done => done,
            BaseFormatAbsent => (BaseFormatAdopted?)null,
            FileCatalogStorageError => null,
        };
        if (committed is { } summary)
        {
            Volatile.Write(ref _catalogId, newCatalogId);
            for (var i = 0; i < failedDeletes.Count; i++)
            {
                var (op, reason) = failedDeletes[i];
                LogBaseDeleteNotReplayed(_logger, op.Kind.ToString(), op.ProjectId, op.BucketId, op.Hlc, op.Origin, reason);
            }

            LogBaseFormatAdopted(_logger, summary.Buckets, summary.Objects, summary.Generations, summary.Tombstones, summary.Deletes, summary.FailedDeletes, summary.Watermark, newCatalogId);
        }

        return adopted;
    }

    private ValueTask<BaseFormatPlanOutcome> ReadBaseFormatPlanAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<BaseFormatPlanOutcome>(
            async (conn, ct) =>
            {
                await using var tx = conn.BeginTransaction(deferred: true);
                var watermark = await ReadMetaLongAsync(conn, tx, OlderFormatWatermarkMetaKey, ct);
                await using (var probe = conn.CreateCommand())
                {
                    probe.Transaction = tx;
                    probe.CommandText = BaseShapedSql;
                    probe.Parameters.AddWithValue("@watermark", watermark);
                    if (Convert.ToInt64(await probe.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                    {
                        return new BaseFormatAbsent();
                    }
                }

                var plan = new BaseFormatPlan();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'file_oplog'), 0);";
                    plan.Watermark = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT id, project_id, name, created_at_ms FROM buckets WHERE hlc = 0 OR origin_node = '';";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        plan.Unversioned.Add(new BaseBucketRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
                    }
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT bucket_id, hlc, origin_node FROM file_oplog WHERE op_kind = @kind AND hlc > 0 AND origin_node <> '';";
                    cmd.Parameters.AddWithValue("@kind", (int)FileOpKind.BucketPut);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var (bucketId, hlc, origin) = (reader.GetString(0), reader.GetInt64(1), reader.GetString(2));
                        if (!plan.BucketPuts.TryGetValue(bucketId, out var current) || CompareVersion(hlc, origin, current.Hlc, current.Origin) > 0)
                        {
                            plan.BucketPuts[bucketId] = (hlc, origin);
                        }
                    }
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT DISTINCT bucket_id, project_id FROM file_oplog WHERE bucket_id <> '' AND project_id <> '';";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        plan.Projects[reader.GetString(0)] = reader.GetString(1);
                    }
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        """
                        SELECT d.op_kind, d.project_id, d.bucket_id, d.hlc, d.origin_node,
                            CASE
                                WHEN d.op_kind <> @bucketDelete THEN NULL
                                WHEN json_valid(d.payload_json) AND json_type(d.payload_json, '$.bucketName') = 'text' THEN d.payload_json
                                ELSE (SELECT json_object('bucketName', json_extract(p.payload_json, '$.name')) FROM file_oplog p
                                      WHERE p.op_kind = @bucketPut AND p.bucket_id = d.bucket_id AND p.project_id = d.project_id
                                         AND json_valid(p.payload_json) AND json_type(p.payload_json, '$.name') = 'text'
                                      ORDER BY p.hlc DESC, p.origin_node DESC LIMIT 1)
                            END
                        FROM file_oplog d
                        WHERE d.catalog_format = 0 AND d.seq > @watermark AND d.op_kind IN (@bucketDelete, @projectPurge) AND d.hlc > 0 AND d.origin_node <> ''
                        ORDER BY d.hlc, d.origin_node;
                        """;
                    cmd.Parameters.AddWithValue("@watermark", watermark);
                    cmd.Parameters.AddWithValue("@bucketPut", (int)FileOpKind.BucketPut);
                    cmd.Parameters.AddWithValue("@bucketDelete", (int)FileOpKind.BucketDelete);
                    cmd.Parameters.AddWithValue("@projectPurge", (int)FileOpKind.ProjectPurge);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        plan.Deletes.Add(new BaseDeleteOp((FileOpKind)reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
                    }
                }

                return plan;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private async ValueTask<BaseFormatAdoptOutcome> AdoptBaseFormatLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        BaseFormatPlan plan,
        Dictionary<string, (long Hlc, string Origin)> versions,
        string newCatalogId,
        List<(BaseDeleteOp Op, string Reason)> failedDeletes,
        CancellationToken cancellationToken)
    {
        foreach (var (bucketId, version) in versions)
        {
            await SetBucketVersionLockedAsync(conn, tx, bucketId, version.Hlc, version.Origin, cancellationToken);
        }

        var objects = await ExecuteLockedAsync(
            conn,
            tx,
            $"UPDATE objects SET hlc = MAX(1, updated_at_ms) << {HlcLogicalBits}, origin_node = '{LegacyOriginPrefix}' || id WHERE hlc = 0 OR origin_node = '';",
            null,
            cancellationToken);
        var generations = await ExecuteLockedAsync(
            conn,
            tx,
            """
            UPDATE objects
            SET gen_hlc = (SELECT b.hlc FROM buckets b WHERE b.id = objects.bucket_id),
                gen_origin = (SELECT b.origin_node FROM buckets b WHERE b.id = objects.bucket_id)
            WHERE gen_hlc = 0 OR gen_origin = '';
            """,
            null,
            cancellationToken);
        var tombstones = await ExecuteLockedAsync(
            conn,
            tx,
            "UPDATE object_tombstones SET project_id = (SELECT b.project_id FROM buckets b WHERE b.id = object_tombstones.bucket_id) WHERE project_id = '' AND EXISTS (SELECT 1 FROM buckets b WHERE b.id = object_tombstones.bucket_id);",
            null,
            cancellationToken);
        foreach (var (bucketId, projectId) in plan.Projects)
        {
            tombstones += await ExecuteLockedAsync(
                conn,
                tx,
                "UPDATE object_tombstones SET project_id = @a WHERE bucket_id = @b AND project_id = '';",
                (projectId, bucketId),
                cancellationToken);
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var deletes = 0;
        for (var i = 0; i < plan.Deletes.Count; i++)
        {
            var item = plan.Deletes[i];
            var applied = await ApplyOpLockedAsync(
                conn,
                tx,
                new FileOpLogRecord(0, item.Hlc, item.Origin, item.Kind, item.ProjectId, item.BucketId, null, null, null, item.NamePayload),
                nowMs,
                cancellationToken);
            var failure = applied switch
            {
                RemoteApplied => null,
                RemoteSkipped => null,
                RemoteOlderFormat older => older.Reason,
                RemoteApplyFailed failed => failed.Reason,
            };
            if (failure is not null)
            {
                failedDeletes.Add((item, failure));
            }

            deletes += applied switch
            {
                RemoteApplied => 1,
                RemoteSkipped => 0,
                RemoteOlderFormat => 0,
                RemoteApplyFailed => 0,
            };
        }

        await ExecuteLockedAsync(conn, tx, "DELETE FROM file_peer_cursors;", null, cancellationToken);
        await WriteMetaLockedAsync(conn, tx, OlderFormatWatermarkMetaKey, plan.Watermark.ToString(CultureInfo.InvariantCulture), cancellationToken);
        await WriteMetaLockedAsync(conn, tx, CatalogIdMetaKey, newCatalogId, cancellationToken);
        return new BaseFormatAdopted(versions.Count, objects, generations, tombstones, deletes, failedDeletes.Count, plan.Watermark, newCatalogId);
    }

    private static async ValueTask<int> ExecuteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sql,
        (string A, string B)? args,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        if (args is { } values)
        {
            cmd.Parameters.AddWithValue("@a", values.A);
            cmd.Parameters.AddWithValue("@b", values.B);
        }

        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed class BaseFormatPlan
    {
        public long Watermark { get; set; }

        public List<BaseBucketRow> Unversioned { get; } = [];

        public Dictionary<string, (long Hlc, string Origin)> BucketPuts { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Projects { get; } = new(StringComparer.Ordinal);

        public List<BaseDeleteOp> Deletes { get; } = [];
    }

    private readonly union BaseFormatPlanOutcome(BaseFormatPlan, BaseFormatAbsent, FileCatalogStorageError);

    private sealed record BaseBucketRow(string Id, string ProjectId, string Name, long CreatedAtMs);

    private sealed record BaseDeleteOp(FileOpKind Kind, string ProjectId, string BucketId, long Hlc, string Origin, string? NamePayload);

    [LoggerMessage(EventId = 4180, Level = LogLevel.Warning, Message = "Adopted a file catalog written by an older build: {Buckets} buckets and {Objects} objects given versions, {Generations} object generations set, {Tombstones} object tombstones given a project, {Deletes} older-format deletes applied and {FailedDeletes} not applied; bucket ids, older-format op-log rows up to seq {Watermark} and tombstones are kept for peers on the older format; catalog id is now {CatalogId} so every peer copies this catalog")]
    private static partial void LogBaseFormatAdopted(ILogger logger, int buckets, int objects, int generations, int tombstones, int deletes, int failedDeletes, long watermark, string catalogId);

    [LoggerMessage(EventId = 4185, Level = LogLevel.Warning, Message = "An older-format {Kind} of {ProjectId}/{BucketId} at {Hlc} from {Origin} could not be applied while adopting the catalog: {Reason}; the op stays in the op log for peers on the older format")]
    private static partial void LogBaseDeleteNotReplayed(ILogger logger, string kind, string projectId, string bucketId, long hlc, string origin, string reason);
}

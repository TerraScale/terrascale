using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string TenantBucketPrefix = "tenant:";
    private const string BucketPageSql = $"""
        SELECT id, project_id, name, object_count, total_bytes, created_at_ms
        FROM buckets b
        WHERE NOT {BucketCoveredSql} AND project_id = @projectId
        """;
    private const string ProjectBucketPageSql = $"""
        {BucketPageSql} AND substr(name, 1, 1) <> '_' AND name <> '{HostedAppsBucketName}'
        """;
    private const string ListProjectBucketsSql = $"""
        {ProjectBucketPageSql}
          AND @afterName < '{TenantBucketPrefix}' AND name > @afterName AND name < '{TenantBucketPrefix}'
        UNION ALL
        {ProjectBucketPageSql}
          AND name >= max('tenant;', @afterName) AND name > @afterName
        ORDER BY name ASC LIMIT @limitPlusOne;
        """;
    private const string ListTenantBucketsSql = $"""
        {BucketPageSql} AND name > @afterName AND name < @upperBound
        ORDER BY name ASC LIMIT @limitPlusOne;
        """;
    private const int TenantIdLength = 32;
    private static readonly SearchValues<char> TenantIdCharacters = SearchValues.Create("0123456789abcdef");

    public static string TenantBucketName(string tenantId, string name) =>
        $"{TenantBucketPrefix}{tenantId}:{name}";

    public static bool IsTenantBucket(string? name) =>
        name?.StartsWith(TenantBucketPrefix, StringComparison.Ordinal) == true;

    public static string? BucketTenantId(string name) =>
        IsValidTenantBucketName(name) ? name.Substring(TenantBucketPrefix.Length, TenantIdLength) : null;

    public static string LogicalBucketName(string name) =>
        IsTenantBucket(name) ? name[(name.LastIndexOf(':') + 1)..] : name;

    private static bool IsValidTenantBucketName(string name)
    {
        var separator = TenantBucketPrefix.Length + TenantIdLength;
        return IsTenantBucket(name)
            && name.Length > separator
            && name[separator] == ':'
            && !name.AsSpan(TenantBucketPrefix.Length, TenantIdLength).ContainsAnyExcept(TenantIdCharacters)
            && Identifiers.IsValidName(name[(separator + 1)..]);
    }

    public async ValueTask<CatalogBucketCreateOutcome> CreateBucketAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new FileCatalogValidation("Project ID is required.");
        }

        if (LocalWriteRefusal is { } refused)
        {
            return refused;
        }

        name ??= string.Empty;
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed) && !IsValidTenantBucketName(name))
        {
            return new FileCatalogValidation("Bucket name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var payloadJson = SerializeBucketPutPayload(trimmed, nowMs);

        return await _db.WriteAsync<CatalogBucketCreateOutcome>(
            async (conn, tx, ct) =>
            {
                var hlc = _clock.Next();
                var id = await ResolveBucketIdLockedAsync(conn, tx, projectId, BucketIdFor(projectId, trimmed), trimmed, ct);
                if (!await InsertBucketLockedAsync(conn, tx, id, projectId, trimmed, nowMs, hlc, _nodeId, ct))
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogConflict($"Bucket '{LogicalBucketName(trimmed)}' already exists.");
                }

                var seq = await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.BucketPut, projectId, id, null, null, null, payloadJson, ct);
                await tx.CommitAsync(ct);
                var record = new FileBucketRecord(id, projectId, trimmed, 0, 0, DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
                OnBucketCreatedLocked(record, hlc, _nodeId);
                NotifyLocalCommit(seq, hlc);
                return record;
            },
            ex => FileCatalogDb.IsUniqueViolation(ex)
                ? new FileCatalogConflict($"Bucket '{LogicalBucketName(trimmed)}' already exists.")
                : new FileCatalogStorageError($"Failed to create bucket '{LogicalBucketName(trimmed)}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogBucketLookupOutcome> GetBucketByNameAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogBucketLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                    FROM buckets b
                    WHERE NOT {BucketCoveredSql} AND project_id = @projectId AND name = @name
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@name", name);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadBucket(reader)
                    : new FileCatalogNotFound($"Bucket '{LogicalBucketName(name)}' not found.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogBucketPageOutcome> ListBucketsAsync(
        string projectId,
        int limit,
        string? afterNameCursor,
        CancellationToken cancellationToken,
        string? tenantId = null)
    {
        var effectiveLimit = Math.Clamp(limit, 1, CursorPagination.MaxLimit);
        var afterName = ResolveCursorKey(afterNameCursor, out _);
        return _db.ReadAsync<CatalogBucketPageOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                var prefix = tenantId is null ? string.Empty : TenantBucketName(tenantId, string.Empty);
                cmd.CommandText = tenantId is null ? ListProjectBucketsSql : ListTenantBucketsSql;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                if (tenantId is not null)
                {
                    cmd.Parameters.AddWithValue("@upperBound", $"{TenantBucketPrefix}{tenantId};");
                }

                cmd.Parameters.AddWithValue("@afterName", prefix + afterName);
                cmd.Parameters.AddWithValue("@limitPlusOne", effectiveLimit + 1);
                var items = new List<FileBucketRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ReadBucket(reader));
                }

                string? nextCursor = null;
                if (items.Count > effectiveLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = EncodeKeyCursor(LogicalBucketName(items[^1].Name));
                }

                return new FileBucketListPage(items, nextCursor);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogBucketPageOutcome> ListAllBucketsAsync(
        string projectId,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogBucketPageOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                    FROM buckets b
                    WHERE NOT {BucketCoveredSql} AND project_id = @projectId AND substr(name, 1, 1) <> '_' AND name <> '{HostedAppsBucketName}'
                    ORDER BY name ASC;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                var items = new List<FileBucketRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ReadBucket(reader));
                }

                return new FileBucketListPage(items, null);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public async ValueTask<CatalogBucketDeleteOutcome> DeleteBucketAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken)
    {
        if (LocalWriteRefusal is { } refused)
        {
            return refused;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var outcome = await _db.WriteAsync<CatalogBucketDeleteOutcome>(
            async (conn, tx, ct) =>
            {
                var hlc = _clock.Next();
                string? bucketId = null;
                string? bucketName = null;
                await using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText = $"SELECT b.id, b.name FROM buckets b WHERE b.project_id = @projectId AND b.name = @name AND NOT {BucketCoveredSql} LIMIT 1;";
                    findCmd.Parameters.AddWithValue("@projectId", projectId);
                    findCmd.Parameters.AddWithValue("@name", name);
                    await using var reader = await findCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        bucketId = reader.GetString(0);
                        bucketName = reader.GetString(1);
                    }
                }

                if (bucketId is null || bucketName is null)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogNotFound($"Bucket '{LogicalBucketName(name)}' not found.");
                }

                _ = await DeleteBucketGenerationLockedAsync(conn, tx, bucketId, projectId, bucketName, hlc, _nodeId, nowMs, ct);
                var seq = await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.BucketDelete, projectId, bucketId, null, null, null, SerializeBucketNamePayload(bucketName), ct);
                await tx.CommitAsync(ct);
                OnBucketDeletedLocked(projectId, bucketId, bucketName);
                NotifyLocalCommit(seq, hlc);
                NotifyJobsEnqueued();
                return new DeletedBucketResult(bucketId, bucketName, 1);
            },
            ex => new FileCatalogStorageError($"Failed to delete bucket '{LogicalBucketName(name)}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        var committed = outcome switch
        {
            DeletedBucketResult => true,
            FileCatalogNotFound => false,
            FileCatalogStorageError => false,
        };
        if (committed && await RetireLegacyBucketAsync(projectId, name, cancellationToken) is FileCatalogStorageError retireFailure)
        {
            LogLegacyRetireFailed(_logger, LegacyBucketsCollection, $"{projectId}/{name}", retireFailure.Message);
        }

        return outcome;
    }

    public async ValueTask<CatalogUnitOutcome> DeleteProjectFilesAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        if (LocalWriteRefusal is { } refused)
        {
            return refused;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var outcome = await _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                var hlc = _clock.Next();
                await DeleteProjectGenerationsLockedAsync(conn, tx, projectId, hlc, _nodeId, nowMs, ct);
                var seq = await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.ProjectPurge, projectId, string.Empty, null, null, null, null, ct);
                await tx.CommitAsync(ct);
                InvalidateProjectCachesLocked(projectId);
                NotifyLocalCommit(seq, hlc);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to delete files for project '{projectId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        NotifyJobsEnqueued();
        return outcome;
    }

    private async ValueTask DeleteProjectGenerationsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        long hlc,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await UpsertProjectTombstoneLockedAsync(conn, tx, projectId, hlc, originNode, nowMs, cancellationToken);
        var buckets = await ListProjectBucketsLockedAsync(conn, tx, projectId, cancellationToken);
        var live = 0;
        for (var i = 0; i < buckets.Count; i++)
        {
            _ = await DeleteBucketGenerationLockedAsync(conn, tx, buckets[i].Id, projectId, buckets[i].Name, hlc, originNode, nowMs, cancellationToken);
            var bucket = await ReadBucketVersionLockedAsync(conn, tx, buckets[i].Id, cancellationToken);
            if (bucket.Found && CompareVersion(bucket.Hlc, bucket.OriginNode, hlc, originNode) > 0)
            {
                live++;
            }
        }

        if (live == 0)
        {
            _ = await CleanupProjectTailLockedAsync(conn, tx, projectId, originNode, nowMs, cancellationToken);
        }
    }

    private async ValueTask<bool> CleanupProjectTailLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var unreferencedBlobs = new List<(string BlobId, string StorageKey)>();
        await using (var orphanCmd = conn.CreateCommand())
        {
            orphanCmd.Transaction = tx;
            orphanCmd.CommandText = "SELECT blob_id, storage_key FROM blobs WHERE project_id = @projectId AND ref_count <= 0 AND state NOT IN (@pending, @deleting);";
            orphanCmd.Parameters.AddWithValue("@projectId", projectId);
            orphanCmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
            orphanCmd.Parameters.AddWithValue("@deleting", BlobStateDeleting);
            await using var reader = await orphanCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                unreferencedBlobs.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var enqueueRemoteDelete = ShouldEnqueueRemoteDelete(originNode);
        for (var i = 0; i < unreferencedBlobs.Count; i++)
        {
            var (blobId, storageKey) = unreferencedBlobs[i];
            await DeleteFetchJobLockedAsync(conn, tx, blobId, cancellationToken);
            if (!enqueueRemoteDelete)
            {
                await TrackPendingCacheDeleteLockedAsync(conn, tx, blobId, cancellationToken);
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM blobs WHERE blob_id = @blobId AND ref_count <= 0 AND NOT EXISTS (SELECT 1 FROM objects WHERE blob_id = @blobId);";
                delCmd.Parameters.AddWithValue("@blobId", blobId);
                await delCmd.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }

            await using (var markCmd = conn.CreateCommand())
            {
                markCmd.Transaction = tx;
                markCmd.CommandText = "UPDATE blobs SET state = @pending WHERE blob_id = @blobId;";
                markCmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
                markCmd.Parameters.AddWithValue("@blobId", blobId);
                await markCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await EnqueueJobLockedAsync(conn, tx, StorageJobKind.DeleteBlob, storageKey, blobId, nowMs, cancellationToken);
        }

        await using var delStatsCmd = conn.CreateCommand();
        delStatsCmd.Transaction = tx;
        delStatsCmd.CommandText = "DELETE FROM project_storage_stats WHERE project_id = @projectId;";
        delStatsCmd.Parameters.AddWithValue("@projectId", projectId);
        await delStatsCmd.ExecuteNonQueryAsync(cancellationToken);
        return enqueueRemoteDelete && unreferencedBlobs.Count > 0;
    }

    private static FileBucketRecord ReadBucket(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));

    private static string SerializeBucketNamePayload(string bucketName)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("bucketName", bucketName);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string SerializeBucketPutPayload(string name, long createdAtMs)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteNumber("createdAtMs", createdAtMs);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

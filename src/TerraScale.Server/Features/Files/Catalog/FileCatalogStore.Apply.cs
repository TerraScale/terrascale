using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private async ValueTask<RemoteApplyOutcome> ApplyBucketPutLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord received,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var op = received;
        if (!TryParseJson(op.PayloadJson, out var doc, out var parseError))
        {
            return new RemoteApplyFailed($"Invalid BucketPut payload: {parseError}");
        }

        string? name;
        long createdAtMs;
        using (doc)
        {
            name = ReadJsonString(doc.RootElement, "name");
            createdAtMs = ReadJsonLong(doc.RootElement, "createdAtMs") ?? nowMs;
        }

        if (name is not { Length: > 0 })
        {
            return new RemoteApplyFailed("BucketPut carries no bucket name.");
        }

        op = op with { BucketId = await ResolveBucketIdLockedAsync(conn, tx, op.ProjectId, op.BucketId, name, cancellationToken) };

        if (Covers(await ReadProjectTombstoneLockedAsync(conn, tx, op.ProjectId, cancellationToken), op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        var tombstone = await ReadBucketTombstoneLockedAsync(conn, tx, op.BucketId, op.ProjectId, name, cancellationToken);
        if (Covers(tombstone, op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        var existing = await ReadBucketVersionLockedAsync(conn, tx, op.BucketId, cancellationToken);
        if (existing.Found && !Covers(tombstone, existing.Hlc, existing.OriginNode))
        {
            if (CompareVersion(op.Hlc, op.OriginNode, existing.Hlc, existing.OriginNode) <= 0)
            {
                return new RemoteSkipped();
            }

            await SetBucketVersionLockedAsync(conn, tx, op.BucketId, op.Hlc, op.OriginNode, cancellationToken);
            return new RemoteApplied();
        }

        if (!tombstone.Found && op.Hlc <= _tombstoneHorizon)
        {
            return HorizonSkip();
        }

        _ = await InsertBucketLockedAsync(conn, tx, op.BucketId, op.ProjectId, name, createdAtMs, op.Hlc, op.OriginNode, cancellationToken);
        return new RemoteApplied();
    }

    private async ValueTask<RemoteApplyOutcome> ApplyBucketDeleteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord received,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveNamedOpLockedAsync(conn, tx, received, cancellationToken);
        return resolved switch
        {
            RemoteApplyFailed failed => failed,
            NamedOp named => await ApplyResolvedBucketDeleteLockedAsync(conn, tx, named.Op, named.BucketName, nowMs, cancellationToken),
        };
    }

    private async ValueTask<RemoteApplyOutcome> ApplyResolvedBucketDeleteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        string? bucketName,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (Covers(await ReadProjectTombstoneLockedAsync(conn, tx, op.ProjectId, cancellationToken), op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        if (_importBlobs is null)
        {
            var dropped = await CountPostDeleteCoveredObjectsLockedAsync(conn, tx, op.BucketId, op.ProjectId, bucketName, op.Hlc, op.OriginNode, cancellationToken);
            if (dropped.Count > 0)
            {
                NoteBucketCoverageDrop(op.ProjectId, dropped.Bucket, dropped.SampleKey, dropped.SampleOrigin, dropped.Count);
            }
        }

        return await DeleteBucketGenerationLockedAsync(conn, tx, op.BucketId, op.ProjectId, bucketName, op.Hlc, op.OriginNode, nowMs, cancellationToken)
            ? new RemoteApplied()
            : new RemoteSkipped();
    }

    private async ValueTask<RemoteApplyOutcome> ApplyProjectPurgeLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (Covers(await ReadProjectTombstoneLockedAsync(conn, tx, op.ProjectId, cancellationToken), op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        await DeleteProjectGenerationsLockedAsync(conn, tx, op.ProjectId, op.Hlc, op.OriginNode, nowMs, cancellationToken);
        return new RemoteApplied();
    }

    private async ValueTask<RemoteApplyOutcome> ApplyObjectPutLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord received,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var op = received;
        if (op.ObjectKey is not { Length: > 0 } objectKey
            || op.BlobId is not { Length: > 0 } blobId
            || op.StorageKey is not { Length: > 0 } storageKey
            || op.PayloadJson is not { Length: > 0 })
        {
            return new RemoteApplyFailed("ObjectPut is missing required fields.");
        }

        if (!TryParseJson(op.PayloadJson, out var doc, out var parseError))
        {
            return new RemoteApplyFailed($"Invalid ObjectPut payload: {parseError}");
        }

        ObjectPutPayload payload;
        using (doc)
        {
            payload = ReadObjectPutPayload(doc.RootElement, nowMs);
        }

        if (payload.Id is not { Length: > 0 } objectId || payload.GenOrigin is not { Length: > 0 } genOrigin || payload.GenHlc <= 0)
        {
            return new RemoteOlderFormat("ObjectPut payload has the older shape, without its bucket generation.");
        }

        op = op with { BucketId = await ResolveBucketIdLockedAsync(conn, tx, op.ProjectId, op.BucketId, payload.BucketName, cancellationToken) };

        await PurgeCoveredObjectLockedAsync(conn, tx, op.BucketId, objectKey, nowMs, cancellationToken);
        var bucketTombstone = await ReadBucketTombstoneLockedAsync(conn, tx, op.BucketId, op.ProjectId, payload.BucketName, cancellationToken);
        var projectTombstone = await ReadProjectTombstoneLockedAsync(conn, tx, op.ProjectId, cancellationToken);
        var coveredByBucket = Covers(bucketTombstone, payload.GenHlc, genOrigin);
        var coveredByProject = !coveredByBucket && Covers(projectTombstone, payload.GenHlc, genOrigin);
        if (coveredByBucket || coveredByProject)
        {
            var covering = coveredByBucket ? bucketTombstone : projectTombstone;
            if (CompareVersion(op.Hlc, op.OriginNode, covering.Hlc, covering.OriginNode) > 0
                || !string.Equals(op.OriginNode, covering.OriginNode, StringComparison.Ordinal))
            {
                NoteBucketCoverageDrop(op.ProjectId, payload.BucketName ?? op.BucketId, objectKey, op.OriginNode);
            }

            return new RemoteSkipped();
        }

        var tombstone = await ReadObjectTombstoneLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        if (Covers(tombstone, op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        var existing = await ReadExistingObjectLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        if (existing.BlobId is not null && CompareVersion(op.Hlc, op.OriginNode, existing.Hlc, existing.OriginNode) <= 0)
        {
            return new RemoteSkipped();
        }

        if (existing.BlobId is null && !tombstone.Found && op.Hlc <= _tombstoneHorizon)
        {
            return HorizonSkip();
        }

        var bucket = await ReadBucketVersionLockedAsync(conn, tx, op.BucketId, cancellationToken);
        if (!bucket.Found || Covers(bucketTombstone, bucket.Hlc, bucket.OriginNode))
        {
            if (!bucketTombstone.Found && payload.GenHlc <= _tombstoneHorizon)
            {
                return HorizonSkip();
            }

            if (payload.BucketName is not { Length: > 0 } bucketName)
            {
                return new RemoteApplyFailed("ObjectPut for an unknown bucket carries no bucket name.");
            }

            _ = await InsertBucketLockedAsync(conn, tx, op.BucketId, op.ProjectId, bucketName, payload.CreatedAtMs, payload.GenHlc, genOrigin, cancellationToken);
        }
        else if (CompareVersion(payload.GenHlc, genOrigin, bucket.Hlc, bucket.OriginNode) > 0)
        {
            await SetBucketVersionLockedAsync(conn, tx, op.BucketId, payload.GenHlc, genOrigin, cancellationToken);
        }

        var sha256Bytes = ParseSha256Bytes(payload.Sha256Hex);
        var sameBlob = existing.BlobId is not null && string.Equals(existing.BlobId, blobId, StringComparison.Ordinal);
        var sharedRemoteBlob = payload.StoredRemotely
            && LocalBlobState == BlobStateRemote
            && _storageScope.Length > 0
            && string.Equals(payload.StorageScope, _storageScope, StringComparison.Ordinal);
        (int State, bool Fetch) placement = _importBlobs is { } imported && imported.TryGetValue(blobId, out var placed)
            ? placed
            : (LocalBlobState, !sharedRemoteBlob);
        var newBlob = await UpsertBlobLockedAsync(
            conn,
            tx,
            new BlobRow(blobId, op.ProjectId, storageKey, sha256Bytes, payload.Crc32C, payload.SizeBytes, placement.State, payload.CreatedAtMs),
            sameBlob ? 0 : 1,
            cancellationToken);
        if ((newBlob.Created && placement.Fetch) || newBlob.Revived)
        {
            await EnqueueFetchJobLockedAsync(conn, tx, blobId, storageKey, nowMs, cancellationToken);
        }

        await UpsertObjectLockedAsync(
            conn,
            tx,
            new ObjectRow(
                op.BucketId,
                objectKey,
                objectId,
                payload.VersionId ?? objectId,
                blobId,
                payload.ContentType,
                payload.SizeBytes,
                sha256Bytes,
                payload.ETag ?? $"\"{payload.Sha256Hex}\"",
                payload.CustomMetaJson,
                payload.CreatedAtMs,
                payload.UpdatedAtMs,
                op.Hlc,
                op.OriginNode,
                payload.GenHlc,
                genOrigin),
            cancellationToken);

        if (tombstone.Found)
        {
            await DeleteObjectTombstoneLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        }

        if (existing.BlobId is not null && !sameBlob)
        {
            _ = await DecrementBlobAndQueueDeleteAsync(
                conn,
                tx,
                existing.BlobId,
                1,
                nowMs,
                cancellationToken,
                enqueueRemoteDelete: ShouldEnqueueRemoteDelete(op.OriginNode));
        }

        return new RemoteApplied();
    }

    private async ValueTask<RemoteApplyOutcome> ApplyObjectDeleteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord received,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveNamedOpLockedAsync(conn, tx, received, cancellationToken);
        return resolved switch
        {
            RemoteApplyFailed failed => failed,
            NamedOp named => await ApplyResolvedObjectDeleteLockedAsync(conn, tx, named.Op, named.BucketName, nowMs, cancellationToken),
        };
    }

    private async ValueTask<RemoteApplyOutcome> ApplyResolvedObjectDeleteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        string? bucketName,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (op.ObjectKey is not { Length: > 0 } objectKey)
        {
            return new RemoteApplyFailed("ObjectDelete is missing its object key.");
        }

        await PurgeCoveredObjectLockedAsync(conn, tx, op.BucketId, objectKey, nowMs, cancellationToken);

        if (Covers(await ReadBucketTombstoneLockedAsync(conn, tx, op.BucketId, op.ProjectId, bucketName, cancellationToken), op.Hlc, op.OriginNode)
            || Covers(await ReadProjectTombstoneLockedAsync(conn, tx, op.ProjectId, cancellationToken), op.Hlc, op.OriginNode)
            || Covers(await ReadObjectTombstoneLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken), op.Hlc, op.OriginNode))
        {
            return new RemoteSkipped();
        }

        var existing = await ReadExistingObjectLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        if (existing.BlobId is not null)
        {
            if (CompareVersion(op.Hlc, op.OriginNode, existing.Hlc, existing.OriginNode) <= 0)
            {
                return new RemoteSkipped();
            }

            await DeleteObjectRowLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
            _ = await DecrementBlobAndQueueDeleteAsync(
                conn,
                tx,
                existing.BlobId,
                1,
                nowMs,
                cancellationToken,
                enqueueRemoteDelete: ShouldEnqueueRemoteDelete(op.OriginNode));
        }
        else if (op.Hlc <= _tombstoneHorizon)
        {
            return HorizonSkip();
        }

        await UpsertObjectTombstoneLockedAsync(conn, tx, op.BucketId, op.ProjectId, objectKey, op.Hlc, op.OriginNode, nowMs, cancellationToken);
        return new RemoteApplied();
    }

    private static async ValueTask<NamedOpOutcome> ResolveNamedOpLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        CancellationToken cancellationToken)
    {
        if (op.PayloadJson is not { Length: > 0 } payloadJson)
        {
            return new NamedOp(op, null);
        }

        if (!TryParseJson(payloadJson, out var doc, out var parseError))
        {
            return new RemoteApplyFailed($"Invalid {op.Kind} payload: {parseError}");
        }

        string? bucketName;
        using (doc)
        {
            bucketName = ReadJsonString(doc.RootElement, "bucketName");
        }

        return new NamedOp(op with { BucketId = await ResolveBucketIdLockedAsync(conn, tx, op.ProjectId, op.BucketId, bucketName, cancellationToken) }, bucketName);
    }

    private static async ValueTask<string> ResolveBucketIdLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        string bucketId,
        string? bucketName,
        CancellationToken cancellationToken)
    {
        if (bucketName is not { Length: > 0 })
        {
            return bucketId;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE((SELECT id FROM buckets WHERE id = @bucketId), (SELECT id FROM buckets WHERE project_id = @projectId AND name = @name), @bucketId);";
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@name", bucketName);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string ?? bucketId;
    }

    private RemoteSkipped HorizonSkip()
    {
        _horizonSkips++;
        return new RemoteSkipped();
    }

    private static async ValueTask<(string? BlobId, long Hlc, string OriginNode)> ReadExistingObjectLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string objectKey,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT blob_id, hlc, origin_node FROM objects WHERE bucket_id = @bucketId AND object_key = @key LIMIT 1;";
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@key", objectKey);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetString(0), reader.GetInt64(1), reader.GetString(2))
            : (null, 0L, string.Empty);
    }

    private static async ValueTask<List<(string Id, string Name)>> ListProjectBucketsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        CancellationToken cancellationToken)
    {
        var ids = new List<(string Id, string Name)>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, name FROM buckets WHERE project_id = @projectId;";
        cmd.Parameters.AddWithValue("@projectId", projectId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add((reader.GetString(0), reader.GetString(1)));
        }

        return ids;
    }

    private static ObjectPutPayload ReadObjectPutPayload(JsonElement root, long fallbackNowMs)
    {
        var sha256Hex = ReadJsonString(root, "sha256") ?? string.Empty;
        var crc = ReadJsonLong(root, "crc32c");
        return new ObjectPutPayload(
            ReadJsonString(root, "id"),
            ReadJsonString(root, "versionId"),
            ReadJsonString(root, "contentType") ?? "application/octet-stream",
            Math.Max(0L, ReadJsonLong(root, "sizeBytes") ?? 0L),
            sha256Hex,
            ReadJsonString(root, "etag"),
            crc is { } value ? (uint)value : null,
            ReadJsonBool(root, "storedRemotely"),
            ReadJsonString(root, "storageScope"),
            ReadJsonString(root, "customMetaJson"),
            ReadJsonLong(root, "createdAtMs") ?? fallbackNowMs,
            ReadJsonLong(root, "updatedAtMs") ?? fallbackNowMs,
            ReadJsonString(root, "bucketName"),
            ReadJsonLong(root, "genHlc") ?? 0L,
            ReadJsonString(root, "genOrigin"));
    }

    private static byte[]? CustomMetaBytes(string? customMetaJson) =>
        customMetaJson is null ? null : Encoding.UTF8.GetBytes(customMetaJson);

    private sealed record ObjectPutPayload(
        string? Id,
        string? VersionId,
        string ContentType,
        long SizeBytes,
        string Sha256Hex,
        string? ETag,
        uint? Crc32C,
        bool StoredRemotely,
        string? StorageScope,
        string? CustomMetaJson,
        long CreatedAtMs,
        long UpdatedAtMs,
        string? BucketName,
        long GenHlc,
        string? GenOrigin);
}

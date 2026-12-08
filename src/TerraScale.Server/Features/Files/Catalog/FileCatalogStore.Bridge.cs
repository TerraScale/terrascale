using System.Buffers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string BridgeJobPrefix = "legacy-bridge:";
    private static readonly TimeSpan UnarmedBridgeDelay = TimeSpan.FromHours(1);

    public ValueTask<CatalogUnitOutcome> EnqueueLegacyBridgeAsync(
        IReadOnlyList<LegacyBridgeOp> ops,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ops);
        if (ops.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        var dueMs = _timeProvider.GetUtcNow().Add(UnarmedBridgeDelay).ToUnixTimeMilliseconds();
        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    INSERT OR IGNORE INTO storage_jobs (job_id, kind, target_key, payload, attempts, next_attempt_ms, last_error)
                    VALUES (@jobId, @kind, @target, @payload, 0, @dueMs, NULL);
                    """;
                var jobId = cmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                cmd.Parameters.AddWithValue("@kind", (int)StorageJobKind.LegacyBridge);
                var target = cmd.Parameters.Add(new SqliteParameter("@target", string.Empty));
                var payload = cmd.Parameters.Add(new SqliteParameter("@payload", string.Empty));
                cmd.Parameters.AddWithValue("@dueMs", dueMs);
                for (var i = 0; i < ops.Count; i++)
                {
                    jobId.Value = BridgeJobPrefix + ops[i].OpId;
                    target.Value = ops[i].Collection + "/" + ops[i].DocId;
                    payload.Value = SerializeBridgePayload(ops[i]);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record legacy file bridge jobs: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> ArmLegacyBridgeAsync(
        IReadOnlyList<string> opIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opIds);
        if (opIds.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE storage_jobs SET next_attempt_ms = @nowMs WHERE job_id = @jobId AND attempts = 0;";
                cmd.Parameters.AddWithValue("@nowMs", nowMs);
                var jobId = cmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                for (var i = 0; i < opIds.Count; i++)
                {
                    jobId.Value = BridgeJobPrefix + opIds[i];
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to arm legacy file bridge jobs: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public async ValueTask<CatalogJobRunOutcome> RunLegacyBridgeJobAsync(StorageJobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (ReadBridgePayload(job.Payload) is not { } op)
        {
            return new FileJobRetry($"Legacy file bridge job '{job.JobId}' has an unreadable payload.");
        }

        var read = await ReadLegacyDocumentAsync(op.Collection, op.DocId, cancellationToken);
        return read switch
        {
            FileCatalogStorageError failure => new FileJobRetry(failure.Message),
            StoredDocument doc when op.IsDelete => true,
            StoredDocument doc => await RunBridgePutAsync(op, doc, cancellationToken),
            FileCatalogNotFound when op.IsDelete => await RunBridgeDeleteAsync(op, cancellationToken),
            FileCatalogNotFound => true,
        };
    }

    private async ValueTask<CatalogJobRunOutcome> RunBridgePutAsync(LegacyBridgeOp op, StoredDocument doc, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _legacyDocsExist, true);
        StoredDocument bucketDoc;
        List<StoredDocument> objects;
        if (string.Equals(op.Collection, LegacyBucketsCollection, StringComparison.Ordinal))
        {
            bucketDoc = doc;
            objects = [];
        }
        else
        {
            if (ReadOptionalString(doc, "bucket_id") is not { Length: > 0 } legacyBucketId)
            {
                return true;
            }

            var found = await ReadLegacyDocumentAsync(LegacyBucketsCollection, legacyBucketId, cancellationToken);
            if (found is not StoredDocument bucket)
            {
                return found switch
                {
                    FileCatalogStorageError failure => new FileJobRetry(failure.Message),
                    FileCatalogNotFound => true,
                    StoredDocument => true,
                };
            }

            bucketDoc = bucket;
            objects = [doc];
        }

        var imported = await ImportLegacyDocumentsAsync([bucketDoc], objects, cancellationToken);
        return imported switch
        {
            FileCatalogStorageError failure => new FileJobRetry(failure.Message),
            LegacyImportResult result when result.Failures.Count > 0 => new FileJobRetry(result.Failures[0]),
            LegacyImportResult result when result.AwaitingBytes > 0 => new FileJobRetry($"Legacy object '{op.DocId}' is catalogued but its bytes are not on this node or in object storage yet; its fetch job keeps retrying."),
            LegacyImportResult => true,
        };
    }

    private async ValueTask<CatalogJobRunOutcome> RunBridgeDeleteAsync(LegacyBridgeOp op, CancellationToken cancellationToken)
    {
        if (op.Resolved is not { } delete)
        {
            return true;
        }

        var applied = await ApplyLegacyDeletesAsync([delete], cancellationToken);
        return applied switch
        {
            bool => true,
            FileCatalogStorageError failure => new FileJobRetry(failure.Message),
        };
    }

    private static string SerializeBridgePayload(LegacyBridgeOp op)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("opId", op.OpId);
            writer.WriteString("collection", op.Collection);
            writer.WriteString("docId", op.DocId);
            writer.WriteBoolean("delete", op.IsDelete);
            if (op.Resolved is { } resolved)
            {
                writer.WriteString("projectId", resolved.ProjectId);
                writer.WriteString("bucketName", resolved.BucketName);
                if (resolved.ObjectKey is not null)
                {
                    writer.WriteString("objectKey", resolved.ObjectKey);
                }

                writer.WriteNumber("hlc", resolved.Hlc);
                writer.WriteString("origin", resolved.OriginNode);
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static LegacyBridgeOp? ReadBridgePayload(string? payload)
    {
        if (payload is not { Length: > 0 } || !TryParseJson(payload, out var doc, out _))
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || ReadJsonString(root, "opId") is not { } opId
                || ReadJsonString(root, "collection") is not { } collection
                || ReadJsonString(root, "docId") is not { } docId
                || !root.TryGetProperty("delete", out var deleteFlag)
                || deleteFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            LegacyFileDelete? resolved = ReadJsonString(root, "projectId") is { } projectId
                && ReadJsonString(root, "bucketName") is { } bucketName
                && ReadJsonString(root, "origin") is { } origin
                && ReadJsonLong(root, "hlc") is { } hlc
                    ? new LegacyFileDelete(projectId, bucketName, ReadJsonString(root, "objectKey"), hlc, origin)
                    : null;
            return new LegacyBridgeOp(opId, collection, docId, deleteFlag.GetBoolean(), resolved);
        }
    }
}

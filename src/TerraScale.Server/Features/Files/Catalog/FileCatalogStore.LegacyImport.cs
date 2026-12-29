using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int LegacyImportChunk = 500;
    private const int MaxLoggedImportFailures = 20;

    private Dictionary<string, (int State, bool Fetch)>? _importBlobs;
    private int _appliedOps;

    private const string FirstImportMetaKey = "legacy_first_import_done";
    private const string BaseImportMetaKey = "migrated_from_system_v1";

    private int _legacyReimportPending;
    private int _firstImportDone;

    public bool TakeLegacyReimport() => Interlocked.Exchange(ref _legacyReimportPending, 0) == 1;

    public void RequeueLegacyReimport() => Volatile.Write(ref _legacyReimportPending, 1);

    private async ValueTask<CatalogUnitOutcome> StartLegacyImportAsync(CancellationToken cancellationToken)
    {
        var state = await _db.ReadAsync<CatalogFlagOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM catalog_meta WHERE key IN (@marker, @baseMarker));";
                cmd.Parameters.AddWithValue("@marker", FirstImportMetaKey);
                cmd.Parameters.AddWithValue("@baseMarker", BaseImportMetaKey);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != 0;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        if (state is FileCatalogStorageError stateFailure)
        {
            return stateFailure;
        }

        Volatile.Write(ref _legacyReimportPending, 1);
        if (state is true)
        {
            Volatile.Write(ref _legacyDocsExist, true);
            Volatile.Write(ref _firstImportDone, 1);
            return true;
        }

        var probe = await _engine.QueryAsync(
            SystemStore.SystemDb,
            LegacyBucketsCollection,
            new QueryRequest(Limit: 1, IncludeTotal: false),
            cancellationToken);
        var sampled = UnwrapLegacyPage(probe);
        if (sampled is FileCatalogStorageError probeFailure)
        {
            return new FileCatalogStorageError($"Failed to probe legacy buckets: {probeFailure.Message}");
        }

        if (sampled is IReadOnlyList<StoredDocument> { Count: > 0 })
        {
            Volatile.Write(ref _legacyDocsExist, true);
            return true;
        }

        return await MarkFirstImportDoneAsync(cancellationToken);
    }

    private async ValueTask<CatalogUnitOutcome> MarkFirstImportDoneAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _firstImportDone) != 0)
        {
            return true;
        }

        var marked = await _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await WriteMetaLockedAsync(conn, tx, FirstImportMetaKey, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record the first legacy file import: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        if (marked is bool)
        {
            Volatile.Write(ref _firstImportDone, 1);
        }

        return marked;
    }

    public async ValueTask<CatalogUnitOutcome> MigrateFromSystemStoreAsync(CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        var bucketRead = await ReadAllLegacyDocumentsAsync(LegacyBucketsCollection, cancellationToken);
        if (bucketRead is FileCatalogStorageError bucketReadFailure)
        {
            return bucketReadFailure;
        }

        var objectRead = await ReadAllLegacyDocumentsAsync(LegacyObjectsCollection, cancellationToken);
        if (objectRead is FileCatalogStorageError objectReadFailure)
        {
            return objectReadFailure;
        }

        var legacyBuckets = DocumentsOf(bucketRead);
        var legacyObjects = DocumentsOf(objectRead);

        Volatile.Write(ref _legacyDocsExist, legacyBuckets.Count > 0 || legacyObjects.Count > 0);
        if (legacyBuckets.Count == 0)
        {
            if (await CleanupLegacyMirrorTasksAsync(cancellationToken) is FileCatalogStorageError cleanupFailure)
            {
                return cleanupFailure;
            }

            return await SweepLegacyDeletesAsync(cancellationToken) switch
            {
                bool => await MarkFirstImportDoneAsync(cancellationToken),
                FileCatalogStorageError sweepFailure => sweepFailure,
            };
        }

        var importedOutcome = await ImportLegacyDocumentsAsync(legacyBuckets, legacyObjects, cancellationToken);
        if (importedOutcome is FileCatalogStorageError importFailure)
        {
            return importFailure;
        }

        if (await SweepLegacyDeletesAsync(cancellationToken) is FileCatalogStorageError sweepError)
        {
            return sweepError;
        }

        var result = importedOutcome switch
        {
            LegacyImportResult imported => imported,
            FileCatalogStorageError => new LegacyImportResult(0, 0, 0, []),
        };

        var elapsedMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
        LogLegacyImport(_logger, legacyBuckets.Count, legacyObjects.Count, result.Imported, result.Skipped, result.Failures.Count, elapsedMs);
        for (var i = 0; i < Math.Min(result.Failures.Count, MaxLoggedImportFailures); i++)
        {
            LogLegacyImportFailure(_logger, result.Failures[i]);
        }

        return await MarkFirstImportDoneAsync(cancellationToken);
    }

    private async ValueTask<LegacyImportOutcome> ImportLegacyDocumentsAsync(
        List<StoredDocument> legacyBuckets,
        List<StoredDocument> legacyObjects,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var awaitingBytes = 0;
        var bucketMap = new Dictionary<string, (string ProjectId, string Name, long CreatedAtMs)>(StringComparer.Ordinal);
        var liveProjects = new Dictionary<string, bool>(StringComparer.Ordinal);
        var bucketOps = new List<FileOpLogRecord>();
        for (var i = 0; i < legacyBuckets.Count; i++)
        {
            var doc = legacyBuckets[i];
            if (ReadOptionalString(doc, "project_id") is not { Length: > 0 } projectId || ReadOptionalString(doc, "name") is not { Length: > 0 } name)
            {
                continue;
            }

            if (!liveProjects.TryGetValue(projectId, out var live))
            {
                var exists = await LegacyProjectExistsAsync(projectId, cancellationToken);
                if (exists is FileCatalogStorageError projectFailure)
                {
                    return projectFailure;
                }

                live = exists is true;
                liveProjects[projectId] = live;
            }

            if (live)
            {
                var createdAtMs = doc.CreatedAt.ToUnixTimeMilliseconds();
                bucketMap[doc.Id] = (projectId, name, createdAtMs);
                bucketOps.Add(new FileOpLogRecord(
                    0,
                    LegacyHlc(createdAtMs),
                    LegacyOriginPrefix + doc.Id,
                    FileOpKind.BucketPut,
                    projectId,
                    doc.Id,
                    null,
                    null,
                    null,
                    SerializeBucketPutPayload(name, createdAtMs)));
            }
        }

        var bucketsApplied = await ApplyLegacyOpsAsync(bucketOps, new Dictionary<string, (int State, bool Fetch)>(StringComparer.Ordinal), cancellationToken);
        if (bucketsApplied is FileCatalogStorageError bucketFailure)
        {
            return bucketFailure;
        }

        var imported = AppliedCount(bucketsApplied);
        var skipped = bucketOps.Count - imported;
        for (var offset = 0; offset < legacyObjects.Count; offset += LegacyImportChunk)
        {
            var chunk = new List<StoredDocument>(Math.Min(LegacyImportChunk, legacyObjects.Count - offset));
            for (var i = offset; i < Math.Min(offset + LegacyImportChunk, legacyObjects.Count); i++)
            {
                chunk.Add(legacyObjects[i]);
            }

            var filtered = await FilterImportableObjectsAsync(bucketMap, chunk, cancellationToken);
            if (filtered is FileCatalogStorageError filterFailure)
            {
                return filterFailure;
            }

            var importable = filtered switch
            {
                List<StoredDocument> kept => kept,
                FileCatalogStorageError => [],
            };

            skipped += chunk.Count - importable.Count;
            var (prepared, prepareFailures) = await PrepareLegacyObjectsAsync(bucketMap, importable, cancellationToken);
            failures.AddRange(prepareFailures);
            var ops = new List<FileOpLogRecord>(prepared.Count);
            var placements = new Dictionary<string, (int State, bool Fetch)>(StringComparer.Ordinal);
            for (var i = 0; i < prepared.Count; i++)
            {
                var item = prepared[i];
                awaitingBytes += item.AwaitingPeers ? 1 : 0;
                var bucket = bucketMap[item.LegacyBucketId];
                ops.Add(LegacyObjectOp(item, bucket));
                placements[item.BlobId] = (item.BlobState, item.AwaitingPeers);
            }

            var appliedOutcome = await ApplyLegacyOpsAsync(ops, placements, cancellationToken);
            if (appliedOutcome is FileCatalogStorageError applyFailure)
            {
                return applyFailure;
            }

            var applied = AppliedCount(appliedOutcome);
            imported += applied;
            skipped += ops.Count - applied;
        }

        return new LegacyImportResult(imported, skipped, awaitingBytes, failures);
    }

    private static int AppliedCount(CatalogCountOutcome applied) =>
        applied switch
        {
            int count => count,
            FileCatalogStorageError => 0,
        };

    private ValueTask<LegacyDocumentsOutcome> FilterImportableObjectsAsync(
        Dictionary<string, (string ProjectId, string Name, long CreatedAtMs)> bucketMap,
        List<StoredDocument> docs,
        CancellationToken cancellationToken)
    {
        var horizon = _tombstoneHorizon;
        return _db.ReadAsync<LegacyDocumentsOutcome>(
            async (conn, ct) =>
            {
                var keep = new List<StoredDocument>(docs.Count);
                await using var rowCmd = conn.CreateCommand();
                rowCmd.CommandText = $"SELECT o.hlc, o.origin_node, EXISTS (SELECT 1 FROM storage_jobs j WHERE j.job_id = @fetchPrefix || o.blob_id) FROM objects o WHERE o.bucket_id = @a AND o.object_key = @b AND NOT {ObjectCoveredSql} LIMIT 1;";
                rowCmd.Parameters.AddWithValue("@fetchPrefix", FetchJobPrefix);
                var rowBucket = rowCmd.Parameters.Add(new SqliteParameter("@a", string.Empty));
                var rowKey = rowCmd.Parameters.Add(new SqliteParameter("@b", string.Empty));
                await using var tombCmd = conn.CreateCommand();
                tombCmd.CommandText = "SELECT hlc, origin_node FROM object_tombstones WHERE bucket_id = @a AND object_key = @b LIMIT 1;";
                var tombBucket = tombCmd.Parameters.Add(new SqliteParameter("@a", string.Empty));
                var tombKey = tombCmd.Parameters.Add(new SqliteParameter("@b", string.Empty));
                await using var bucketTombCmd = conn.CreateCommand();
                bucketTombCmd.CommandText =
                    """
                    SELECT hlc, origin_node FROM (
                        SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_id = @a
                        UNION ALL
                        SELECT hlc, origin_node FROM bucket_tombstones WHERE bucket_name <> '' AND project_id = @p AND bucket_name = @n
                    ) ORDER BY hlc DESC, origin_node DESC LIMIT 1;
                    """;
                var bucketTombId = bucketTombCmd.Parameters.Add(new SqliteParameter("@a", string.Empty));
                var bucketTombProject = bucketTombCmd.Parameters.Add(new SqliteParameter("@p", string.Empty));
                var bucketTombName = bucketTombCmd.Parameters.Add(new SqliteParameter("@n", string.Empty));
                await using var localIdCmd = conn.CreateCommand();
                localIdCmd.CommandText = "SELECT COALESCE((SELECT id FROM buckets WHERE id = @a), (SELECT id FROM buckets WHERE project_id = @p AND name = @n), @a);";
                var localIdLegacy = localIdCmd.Parameters.Add(new SqliteParameter("@a", string.Empty));
                var localIdProject = localIdCmd.Parameters.Add(new SqliteParameter("@p", string.Empty));
                var localIdName = localIdCmd.Parameters.Add(new SqliteParameter("@n", string.Empty));
                var localIds = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 0; i < docs.Count; i++)
                {
                    var doc = docs[i];
                    if (ReadOptionalString(doc, "bucket_id") is not { } legacyBucketId || !bucketMap.TryGetValue(legacyBucketId, out var bucket))
                    {
                        continue;
                    }

                    if (ReadOptionalString(doc, "object_key") is not { Length: > 0 } rawKey)
                    {
                        keep.Add(doc);
                        continue;
                    }

                    if (!localIds.TryGetValue(legacyBucketId, out var bucketId))
                    {
                        localIdLegacy.Value = legacyBucketId;
                        localIdProject.Value = bucket.ProjectId;
                        localIdName.Value = bucket.Name;
                        bucketId = await localIdCmd.ExecuteScalarAsync(ct) as string ?? legacyBucketId;
                        localIds[legacyBucketId] = bucketId;
                    }

                    var key = rawKey.Replace('\\', '/').TrimStart('/');
                    var hlc = LegacyHlc(doc.UpdatedAt.ToUnixTimeMilliseconds());
                    var origin = LegacyOriginPrefix + doc.Id;
                    bucketTombId.Value = bucketId;
                    bucketTombProject.Value = bucket.ProjectId;
                    bucketTombName.Value = bucket.Name;
                    var bucketTomb = await ReadVersionAsync(bucketTombCmd, ct);
                    if (Covers(bucketTomb, LegacyHlc(bucket.CreatedAtMs), LegacyOriginPrefix + legacyBucketId))
                    {
                        continue;
                    }

                    rowBucket.Value = bucketId;
                    rowKey.Value = key;
                    var (row, bytesAwaited) = await ReadRowAwaitingAsync(rowCmd, ct);
                    tombBucket.Value = bucketId;
                    tombKey.Value = key;
                    var tomb = await ReadVersionAsync(tombCmd, ct);
                    var order = row.Found ? CompareVersion(hlc, origin, row.Hlc, row.OriginNode) : 1;
                    var behindRow = order < 0 || (order == 0 && !bytesAwaited);
                    var pastHorizon = !row.Found && !tomb.Found && hlc <= horizon;
                    if (!behindRow && !Covers(tomb, hlc, origin) && !pastHorizon)
                    {
                        keep.Add(doc);
                    }
                }

                return keep;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask<RowVersion> ReadVersionAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RowVersion(true, reader.GetInt64(0), reader.GetString(1))
            : new RowVersion(false, 0, string.Empty);
    }

    private static async ValueTask<(RowVersion Row, bool BytesAwaited)> ReadRowAwaitingAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (new RowVersion(true, reader.GetInt64(0), reader.GetString(1)), reader.GetInt64(2) != 0)
            : (new RowVersion(false, 0, string.Empty), false);
    }

    private ValueTask<CatalogCountOutcome> ApplyLegacyOpsAsync(
        List<FileOpLogRecord> ops,
        Dictionary<string, (int State, bool Fetch)> placements,
        CancellationToken cancellationToken)
    {
        if (ops.Count == 0)
        {
            return ValueTask.FromResult<CatalogCountOutcome>(0);
        }

        return _db.WriteAsync<CatalogCountOutcome>(
            async (conn, tx, ct) =>
            {
                _importBlobs = placements;
                _appliedOps = 0;
                ClearPendingCacheFileDeletes();
                try
                {
                    var relayed = await ApplyAndRelayLockedAsync(conn, tx, ops, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ct);
                    if (RelayResult(relayed) is FileCatalogStorageError failure)
                    {
                        await tx.RollbackAsync(ct);
                        return failure;
                    }

                    await tx.CommitAsync(ct);
                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    if (_appliedOps > 0)
                    {
                        ClearCatalogCachesLocked();
                    }

                    return _appliedOps;
                }
                finally
                {
                    _importBlobs = null;
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => new FileCatalogStorageError($"Legacy file catalog import failed: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private FileOpLogRecord LegacyObjectOp(PreparedLegacyObject item, (string ProjectId, string Name, long CreatedAtMs) bucket)
    {
        var genHlc = LegacyHlc(bucket.CreatedAtMs);
        var genOrigin = LegacyOriginPrefix + item.LegacyBucketId;
        var storedRemotely = item.BlobState == BlobStateRemote;
        var storageScope = storedRemotely && !item.AwaitingPeers && _storageScope.Length > 0
            ? _storageScope
            : null;
        var payload = SerializeObjectPutPayload(
            item.DocId,
            item.DocId,
            item.ContentType,
            item.SizeBytes,
            item.Sha256Hex,
            $"\"{item.Sha256Hex}\"",
            item.Crc32C,
            storedRemotely,
            null,
            item.CreatedAtMs,
            item.UpdatedAtMs,
            bucket.Name,
            genHlc,
            genOrigin,
            storageScope);
        return new FileOpLogRecord(
            0,
            LegacyHlc(item.UpdatedAtMs),
            LegacyOriginPrefix + item.DocId,
            FileOpKind.ObjectPut,
            bucket.ProjectId,
            item.LegacyBucketId,
            item.ObjectKey,
            item.BlobId,
            item.StorageKey,
            payload);
    }

    private sealed record LegacyImportResult(int Imported, int Skipped, int AwaitingBytes, List<string> Failures);

    [LoggerMessage(EventId = 4194, Level = LogLevel.Information, Message = "Legacy file import scanned {Buckets} buckets and {Objects} objects: {Imported} applied, {Skipped} already current or superseded, {Failed} failed, in {ElapsedMs} ms")]
    private static partial void LogLegacyImport(ILogger logger, int buckets, int objects, int imported, int skipped, int failed, long elapsedMs);

    [LoggerMessage(EventId = 4195, Level = LogLevel.Warning, Message = "Legacy file import could not import an object and will retry at the next start: {Reason}")]
    private static partial void LogLegacyImportFailure(ILogger logger, string reason);
}

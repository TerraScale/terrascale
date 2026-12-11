using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogDb
{
    private const string FastInsertBlobSql =
        "INSERT INTO blobs (blob_id, project_id, storage_key, sha256, crc32c, size_bytes, state, ref_count, created_at_ms) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, 1, ?8);";

    private const string FastInsertObjectSql =
        "INSERT INTO objects (bucket_id, object_key, id, version_id, blob_id, content_type, size_bytes, sha256, etag, custom_meta, created_at_ms, updated_at_ms, hlc, origin_node, gen_hlc, gen_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16);";

    private const string FastInsertOpLogSql =
        "INSERT INTO file_oplog (hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json, catalog_format) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);";

    private sqlite3_stmt? _fastInsertBlobStmt;
    private sqlite3_stmt? _fastInsertObjectStmt;
    private sqlite3_stmt? _fastInsertOpLogStmt;

    internal long ExecuteFastObjectCommit(
        SqliteConnection conn,
        string blobId,
        string projectId,
        string storageKey,
        byte[] sha256Bytes,
        uint? crc32c,
        long sizeBytes,
        int blobState,
        long nowMs,
        string bucketId,
        string objectKey,
        string objectId,
        string versionId,
        string contentType,
        string etag,
        byte[]? customMetaBytes,
        long createdAtMs,
        long hlc,
        string originNode,
        long genHlc,
        string genOrigin,
        int opKind,
        string payloadJson,
        int catalogFormat)
    {
        var db = conn.Handle ?? throw new InvalidOperationException("SQLite write connection is not open.");
        EnsureFastCommitStatements(db);
        StepBlobInsert(db, _fastInsertBlobStmt!, blobId, projectId, storageKey, sha256Bytes, crc32c, sizeBytes, blobState, nowMs);
        StepObjectInsert(db, _fastInsertObjectStmt!, bucketId, objectKey, objectId, versionId, blobId, contentType, sizeBytes, sha256Bytes, etag, customMetaBytes, createdAtMs, nowMs, hlc, originNode, genHlc, genOrigin);
        StepOpLogInsert(db, _fastInsertOpLogStmt!, hlc, originNode, opKind, projectId, bucketId, objectKey, blobId, storageKey, payloadJson, catalogFormat);
        return raw.sqlite3_last_insert_rowid(db);
    }

    private void EnsureFastCommitStatements(sqlite3 db)
    {
        _fastInsertBlobStmt ??= PrepareFastStatement(db, FastInsertBlobSql);
        _fastInsertObjectStmt ??= PrepareFastStatement(db, FastInsertObjectSql);
        _fastInsertOpLogStmt ??= PrepareFastStatement(db, FastInsertOpLogSql);
    }

    private static sqlite3_stmt PrepareFastStatement(sqlite3 db, string sql)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
        if (rc != raw.SQLITE_OK)
        {
            stmt?.Dispose();
            SqliteException.ThrowExceptionForRC(rc, db);
        }

        return stmt ?? throw new InvalidOperationException("SQLite statement preparation returned null.");
    }

    private static void StepBlobInsert(
        sqlite3 db,
        sqlite3_stmt stmt,
        string blobId,
        string projectId,
        string storageKey,
        byte[] sha256Bytes,
        uint? crc32c,
        long sizeBytes,
        int blobState,
        long nowMs)
    {
        try
        {
            raw.sqlite3_bind_text(stmt, 1, blobId);
            raw.sqlite3_bind_text(stmt, 2, projectId);
            raw.sqlite3_bind_text(stmt, 3, storageKey);
            raw.sqlite3_bind_blob(stmt, 4, sha256Bytes);
            if (crc32c is { } crc)
            {
                raw.sqlite3_bind_int64(stmt, 5, crc);
            }
            else
            {
                raw.sqlite3_bind_null(stmt, 5);
            }

            raw.sqlite3_bind_int64(stmt, 6, sizeBytes);
            raw.sqlite3_bind_int(stmt, 7, blobState);
            raw.sqlite3_bind_int64(stmt, 8, nowMs);
            var rc = raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_DONE)
            {
                SqliteException.ThrowExceptionForRC(rc, db);
            }
        }
        finally
        {
            raw.sqlite3_reset(stmt);
            raw.sqlite3_clear_bindings(stmt);
        }
    }

    private static void StepObjectInsert(
        sqlite3 db,
        sqlite3_stmt stmt,
        string bucketId,
        string objectKey,
        string objectId,
        string versionId,
        string blobId,
        string contentType,
        long sizeBytes,
        byte[] sha256Bytes,
        string etag,
        byte[]? customMetaBytes,
        long createdAtMs,
        long updatedAtMs,
        long hlc,
        string originNode,
        long genHlc,
        string genOrigin)
    {
        try
        {
            raw.sqlite3_bind_text(stmt, 1, bucketId);
            raw.sqlite3_bind_text(stmt, 2, objectKey);
            raw.sqlite3_bind_text(stmt, 3, objectId);
            raw.sqlite3_bind_text(stmt, 4, versionId);
            raw.sqlite3_bind_text(stmt, 5, blobId);
            raw.sqlite3_bind_text(stmt, 6, contentType);
            raw.sqlite3_bind_int64(stmt, 7, sizeBytes);
            raw.sqlite3_bind_blob(stmt, 8, sha256Bytes);
            raw.sqlite3_bind_text(stmt, 9, etag);
            if (customMetaBytes is not null)
            {
                raw.sqlite3_bind_blob(stmt, 10, customMetaBytes);
            }
            else
            {
                raw.sqlite3_bind_null(stmt, 10);
            }

            raw.sqlite3_bind_int64(stmt, 11, createdAtMs);
            raw.sqlite3_bind_int64(stmt, 12, updatedAtMs);
            raw.sqlite3_bind_int64(stmt, 13, hlc);
            raw.sqlite3_bind_text(stmt, 14, originNode);
            raw.sqlite3_bind_int64(stmt, 15, genHlc);
            raw.sqlite3_bind_text(stmt, 16, genOrigin);
            var rc = raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_DONE)
            {
                SqliteException.ThrowExceptionForRC(rc, db);
            }
        }
        finally
        {
            raw.sqlite3_reset(stmt);
            raw.sqlite3_clear_bindings(stmt);
        }
    }

    private static void StepOpLogInsert(
        sqlite3 db,
        sqlite3_stmt stmt,
        long hlc,
        string originNode,
        int opKind,
        string projectId,
        string bucketId,
        string objectKey,
        string blobId,
        string storageKey,
        string payloadJson,
        int catalogFormat)
    {
        try
        {
            raw.sqlite3_bind_int64(stmt, 1, hlc);
            raw.sqlite3_bind_text(stmt, 2, originNode);
            raw.sqlite3_bind_int(stmt, 3, opKind);
            raw.sqlite3_bind_text(stmt, 4, projectId);
            raw.sqlite3_bind_text(stmt, 5, bucketId);
            raw.sqlite3_bind_text(stmt, 6, objectKey);
            raw.sqlite3_bind_text(stmt, 7, blobId);
            raw.sqlite3_bind_text(stmt, 8, storageKey);
            raw.sqlite3_bind_text(stmt, 9, payloadJson);
            raw.sqlite3_bind_int(stmt, 10, catalogFormat);
            var rc = raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_DONE)
            {
                SqliteException.ThrowExceptionForRC(rc, db);
            }
        }
        finally
        {
            raw.sqlite3_reset(stmt);
            raw.sqlite3_clear_bindings(stmt);
        }
    }

    private void DisposeFastCommitStatements()
    {
        _fastInsertBlobStmt?.Dispose();
        _fastInsertBlobStmt = null;
        _fastInsertObjectStmt?.Dispose();
        _fastInsertObjectStmt = null;
        _fastInsertOpLogStmt?.Dispose();
        _fastInsertOpLogStmt = null;
    }
}

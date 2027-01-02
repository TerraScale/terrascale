using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Server.Features.StorageMigration;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogDb : IDisposable, IAsyncDisposable
{
    public const int SqliteConstraintCode = 19;
    public const int SqliteConstraintUnique = 2067;
    public const int SqliteConstraintPrimaryKey = 1555;
    public const int SqliteConstraintForeignKey = 787;
    public const int CommandTimeoutSeconds = 10;

    private const string CreateDatabasePragmas =
        "PRAGMA page_size = 8192; PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL;";

    private const string ExistingDatabasePragmas =
        "PRAGMA journal_mode = WAL;";

    private const long WalTruncateThresholdBytes = 4L * 1024 * 1024;

    private const string ConnectionPragmas =
        "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -32768; PRAGMA mmap_size = 268435456; PRAGMA wal_autocheckpoint = 500; PRAGMA journal_size_limit = 67108864;";

    private const string WriteOnlyPragmas =
        "PRAGMA recursive_triggers = OFF;";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS catalog_meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS buckets (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            name TEXT NOT NULL,
            object_count INTEGER NOT NULL DEFAULT 0,
            total_bytes INTEGER NOT NULL DEFAULT 0,
            created_at_ms INTEGER NOT NULL,
            hlc INTEGER NOT NULL DEFAULT 0,
            origin_node TEXT NOT NULL DEFAULT '',
            UNIQUE(project_id, name)
        ) STRICT;

        DROP INDEX IF EXISTS idx_buckets_project_name;

        CREATE TABLE IF NOT EXISTS project_storage_stats (
            project_id TEXT PRIMARY KEY,
            bucket_count INTEGER NOT NULL DEFAULT 0,
            object_count INTEGER NOT NULL DEFAULT 0,
            total_bytes INTEGER NOT NULL DEFAULT 0,
            updated_at_ms INTEGER NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS blobs (
            blob_id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            storage_key TEXT NOT NULL UNIQUE,
            sha256 BLOB NOT NULL,
            crc32c INTEGER,
            size_bytes INTEGER NOT NULL,
            state INTEGER NOT NULL,
            ref_count INTEGER NOT NULL DEFAULT 0,
            created_at_ms INTEGER NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_blobs_project ON blobs(project_id);

        CREATE TABLE IF NOT EXISTS objects (
            bucket_id TEXT NOT NULL REFERENCES buckets(id) ON DELETE CASCADE,
            object_key TEXT NOT NULL,
            id TEXT NOT NULL,
            version_id TEXT NOT NULL,
            blob_id TEXT NOT NULL REFERENCES blobs(blob_id),
            content_type TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            sha256 BLOB NOT NULL,
            etag TEXT NOT NULL,
            custom_meta BLOB,
            created_at_ms INTEGER NOT NULL,
            updated_at_ms INTEGER NOT NULL,
            hlc INTEGER NOT NULL DEFAULT 0,
            origin_node TEXT NOT NULL DEFAULT '',
            gen_hlc INTEGER NOT NULL DEFAULT 0,
            gen_origin TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(bucket_id, object_key)
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_objects_blob ON objects(blob_id);

        CREATE TABLE IF NOT EXISTS object_tombstones (
            bucket_id TEXT NOT NULL,
            project_id TEXT NOT NULL DEFAULT '',
            object_key TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted_at_ms INTEGER NOT NULL,
            PRIMARY KEY (bucket_id, object_key)
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_object_tombstones_hlc ON object_tombstones(hlc);

        CREATE TABLE IF NOT EXISTS bucket_tombstones (
            bucket_id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted_at_ms INTEGER NOT NULL,
            bucket_name TEXT NOT NULL DEFAULT ''
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_bucket_tombstones_hlc ON bucket_tombstones(hlc);

        CREATE TABLE IF NOT EXISTS project_tombstones (
            project_id TEXT PRIMARY KEY,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted_at_ms INTEGER NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS multipart_uploads (
            upload_id TEXT PRIMARY KEY,
            bucket_id TEXT NOT NULL REFERENCES buckets(id) ON DELETE CASCADE,
            object_key TEXT NOT NULL,
            blob_id TEXT NOT NULL,
            s3_upload_id TEXT NOT NULL,
            storage_key TEXT NOT NULL,
            content_type TEXT NOT NULL,
            expires_at_ms INTEGER NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS multipart_parts (
            upload_id TEXT NOT NULL REFERENCES multipart_uploads(upload_id) ON DELETE CASCADE,
            part_number INTEGER NOT NULL,
            size_bytes INTEGER NOT NULL,
            etag TEXT NOT NULL,
            sha256 BLOB,
            PRIMARY KEY(upload_id, part_number)
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS local_cache (
            blob_id TEXT PRIMARY KEY REFERENCES blobs(blob_id) ON DELETE CASCADE,
            storage_key TEXT NOT NULL,
            local_path TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            last_accessed_ms INTEGER NOT NULL,
            pin_count INTEGER NOT NULL DEFAULT 0
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_local_cache_lru ON local_cache(pin_count, last_accessed_ms);

        CREATE TABLE IF NOT EXISTS storage_jobs (
            job_id TEXT PRIMARY KEY,
            kind INTEGER NOT NULL,
            target_key TEXT NOT NULL,
            payload TEXT,
            attempts INTEGER NOT NULL DEFAULT 0,
            next_attempt_ms INTEGER NOT NULL,
            last_error TEXT
        ) STRICT, WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_storage_jobs_due ON storage_jobs(kind, next_attempt_ms);
        DROP INDEX IF EXISTS idx_storage_jobs_payload;

        CREATE INDEX IF NOT EXISTS idx_storage_jobs_kind_payload ON storage_jobs(kind, payload);

        CREATE TABLE IF NOT EXISTS file_oplog (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            op_kind INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            bucket_id TEXT NOT NULL,
            object_key TEXT,
            blob_id TEXT,
            storage_key TEXT,
            payload_json TEXT,
            catalog_format INTEGER NOT NULL DEFAULT 0
        ) STRICT;

        CREATE INDEX IF NOT EXISTS idx_file_oplog_origin ON file_oplog(origin_node, hlc);

        CREATE TABLE IF NOT EXISTS file_peer_cursors (
            peer_node TEXT PRIMARY KEY,
            catalog_id TEXT NOT NULL,
            last_seq INTEGER NOT NULL,
            updated_at_ms INTEGER NOT NULL,
            last_hlc INTEGER NOT NULL DEFAULT 0,
            caught_up_hlc INTEGER NOT NULL DEFAULT 0,
            caught_up_at_ms INTEGER NOT NULL DEFAULT 0
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS file_reconcile_holds (
            peer_node TEXT NOT NULL,
            project_id TEXT NOT NULL,
            bucket_name TEXT NOT NULL,
            catalog_id TEXT NOT NULL,
            phase TEXT NOT NULL,
            row_count INTEGER NOT NULL,
            held_at_ms INTEGER NOT NULL,
            seen_at_ms INTEGER NOT NULL,
            PRIMARY KEY (peer_node, project_id, bucket_name)
        ) STRICT, WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS file_peer_acks (
            peer_node TEXT PRIMARY KEY,
            acked_seq INTEGER NOT NULL,
            advanced_at_ms INTEGER NOT NULL
        ) STRICT, WITHOUT ROWID;

        CREATE TRIGGER IF NOT EXISTS trg_buckets_ai AFTER INSERT ON buckets
        BEGIN
            INSERT INTO project_storage_stats (project_id, bucket_count, object_count, total_bytes, updated_at_ms)
            VALUES (NEW.project_id, 1, NEW.object_count, NEW.total_bytes, NEW.created_at_ms)
            ON CONFLICT(project_id) DO UPDATE SET
                bucket_count = bucket_count + 1,
                object_count = object_count + NEW.object_count,
                total_bytes = total_bytes + NEW.total_bytes,
                updated_at_ms = MAX(updated_at_ms, NEW.created_at_ms);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_objects_ai AFTER INSERT ON objects
        BEGIN
            UPDATE buckets
            SET object_count = object_count + 1,
                total_bytes = total_bytes + NEW.size_bytes
            WHERE id = NEW.bucket_id;
            INSERT INTO project_storage_stats (project_id, bucket_count, object_count, total_bytes, updated_at_ms)
            SELECT project_id, 0, 1, NEW.size_bytes, NEW.updated_at_ms
            FROM buckets WHERE id = NEW.bucket_id
            ON CONFLICT(project_id) DO UPDATE SET
                object_count = object_count + 1,
                total_bytes = total_bytes + NEW.size_bytes,
                updated_at_ms = MAX(updated_at_ms, NEW.updated_at_ms);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_objects_au AFTER UPDATE OF size_bytes ON objects
        BEGIN
            UPDATE buckets
            SET total_bytes = MAX(0, total_bytes - OLD.size_bytes + NEW.size_bytes)
            WHERE id = NEW.bucket_id;
            UPDATE project_storage_stats
            SET total_bytes = MAX(0, total_bytes - OLD.size_bytes + NEW.size_bytes),
                updated_at_ms = MAX(updated_at_ms, NEW.updated_at_ms)
            WHERE project_id = (SELECT project_id FROM buckets WHERE id = NEW.bucket_id);
        END;
        """;

    private const string IndexSql = """
        CREATE INDEX IF NOT EXISTS idx_objects_legacy_origin ON objects(origin_node) WHERE origin_node LIKE 'legacy:%';
        CREATE INDEX IF NOT EXISTS idx_buckets_legacy_origin ON buckets(origin_node) WHERE origin_node LIKE 'legacy:%';
        CREATE INDEX IF NOT EXISTS idx_file_oplog_older_format ON file_oplog(seq) WHERE catalog_format = 0;
        CREATE INDEX IF NOT EXISTS idx_objects_unversioned ON objects(bucket_id) WHERE hlc = 0 OR origin_node = '' OR gen_hlc = 0 OR gen_origin = '';
        CREATE INDEX IF NOT EXISTS idx_bucket_tombstones_name ON bucket_tombstones(project_id, bucket_name) WHERE bucket_name <> '';
        CREATE INDEX IF NOT EXISTS idx_blobs_project_sha256 ON blobs (project_id, sha256) WHERE ref_count > 0;

        DROP TRIGGER IF EXISTS trg_buckets_ad;
        CREATE TRIGGER trg_buckets_ad AFTER DELETE ON buckets
        WHEN NOT EXISTS (
            SELECT 1 FROM bucket_tombstones bt
            WHERE (bt.bucket_id = OLD.id OR (bt.bucket_name <> '' AND bt.project_id = OLD.project_id AND bt.bucket_name = OLD.name))
              AND (OLD.hlc < bt.hlc OR (OLD.hlc = bt.hlc AND OLD.origin_node <= bt.origin_node)))
        BEGIN
            UPDATE project_storage_stats
            SET bucket_count = MAX(0, bucket_count - 1),
                object_count = MAX(0, object_count - OLD.object_count),
                total_bytes = MAX(0, total_bytes - OLD.total_bytes),
                updated_at_ms = MAX(updated_at_ms, OLD.created_at_ms)
            WHERE project_id = OLD.project_id;
        END;

        DROP TRIGGER IF EXISTS trg_buckets_revive;
        CREATE TRIGGER trg_buckets_revive AFTER UPDATE OF hlc, origin_node ON buckets
        WHEN EXISTS (
            SELECT 1 FROM bucket_tombstones bt
            WHERE (bt.bucket_id = OLD.id OR (bt.bucket_name <> '' AND bt.project_id = OLD.project_id AND bt.bucket_name = OLD.name))
              AND (OLD.hlc < bt.hlc OR (OLD.hlc = bt.hlc AND OLD.origin_node <= bt.origin_node)))
          AND NOT EXISTS (
            SELECT 1 FROM bucket_tombstones bt
            WHERE (bt.bucket_id = NEW.id OR (bt.bucket_name <> '' AND bt.project_id = NEW.project_id AND bt.bucket_name = NEW.name))
              AND (NEW.hlc < bt.hlc OR (NEW.hlc = bt.hlc AND NEW.origin_node <= bt.origin_node)))
        BEGIN
            UPDATE project_storage_stats SET bucket_count = bucket_count + 1 WHERE project_id = NEW.project_id;
        END;

        DROP TRIGGER IF EXISTS trg_objects_ad;
        CREATE TRIGGER trg_objects_ad AFTER DELETE ON objects
        WHEN NOT EXISTS (
            SELECT 1 FROM bucket_tombstones bt
            WHERE bt.bucket_id = OLD.bucket_id AND (OLD.gen_hlc < bt.hlc OR (OLD.gen_hlc = bt.hlc AND OLD.gen_origin <= bt.origin_node)))
          AND NOT EXISTS (
            SELECT 1 FROM buckets ob JOIN bucket_tombstones bt ON bt.project_id = ob.project_id AND bt.bucket_name = ob.name
            WHERE ob.id = OLD.bucket_id AND bt.bucket_name <> '' AND (OLD.gen_hlc < bt.hlc OR (OLD.gen_hlc = bt.hlc AND OLD.gen_origin <= bt.origin_node)))
        BEGIN
            UPDATE buckets
            SET object_count = MAX(0, object_count - 1),
                total_bytes = MAX(0, total_bytes - OLD.size_bytes)
            WHERE id = OLD.bucket_id;
            UPDATE project_storage_stats
            SET object_count = MAX(0, object_count - 1),
                total_bytes = MAX(0, total_bytes - OLD.size_bytes),
                updated_at_ms = MAX(updated_at_ms, OLD.updated_at_ms)
            WHERE project_id = (SELECT project_id FROM buckets WHERE id = OLD.bucket_id);
        END;
        """;

    private static readonly ConditionalWeakTable<sqlite3, StrongBox<int>> ConfiguredReadHandles = new();

    private static readonly (string Table, string Column, string Definition)[] AddedColumns =
    [
        ("objects", "hlc", "INTEGER NOT NULL DEFAULT 0"),
        ("objects", "origin_node", "TEXT NOT NULL DEFAULT ''"),
        ("objects", "gen_hlc", "INTEGER NOT NULL DEFAULT 0"),
        ("objects", "gen_origin", "TEXT NOT NULL DEFAULT ''"),
        ("object_tombstones", "project_id", "TEXT NOT NULL DEFAULT ''"),
        ("buckets", "hlc", "INTEGER NOT NULL DEFAULT 0"),
        ("buckets", "origin_node", "TEXT NOT NULL DEFAULT ''"),
        ("file_peer_cursors", "last_hlc", "INTEGER NOT NULL DEFAULT 0"),
        ("file_peer_cursors", "caught_up_hlc", "INTEGER NOT NULL DEFAULT 0"),
        ("file_peer_cursors", "caught_up_at_ms", "INTEGER NOT NULL DEFAULT 0"),
        ("file_oplog", "catalog_format", "INTEGER NOT NULL DEFAULT 0"),
        ("bucket_tombstones", "bucket_name", "TEXT NOT NULL DEFAULT ''"),
    ];

    private readonly string _writeConnectionString;
    private readonly string _readConnectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private SqliteConnection? _writeConnection;
    private int _initialized;
    private int _disposed;
    private bool _autoVacuumChecked;

    public FileCatalogDb(ServerConfig serverConfig)
        : this(Path.Combine(serverConfig.DataDirectory, "files.sqlite"))
    {
    }

    public FileCatalogDb(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        _writeConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = CommandTimeoutSeconds,
        }.ToString();
        _readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = CommandTimeoutSeconds,
        }.ToString();
    }

    public string DatabasePath { get; }

    public static bool IsUniqueViolation(SqliteException ex) =>
        ex.SqliteExtendedErrorCode is SqliteConstraintUnique or SqliteConstraintPrimaryKey
        || (ex.SqliteErrorCode == SqliteConstraintCode && ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));

    public static bool IsForeignKeyViolation(SqliteException ex) =>
        ex.SqliteExtendedErrorCode == SqliteConstraintForeignKey
        || (ex.SqliteErrorCode == SqliteConstraintCode && ex.Message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase));

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureWriteConnectionLockedAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public bool HasWriteInFlight => _writeGate.CurrentCount == 0;

    public async ValueTask<T> WriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> operation,
        Func<SqliteException, T> onSqliteError,
        Func<string, T> onError,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writeGate.WaitAsync(cancellationToken);
        SqliteTransaction? transaction = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var conn = await EnsureWriteConnectionLockedAsync(cancellationToken);
            transaction = conn.BeginTransaction(deferred: false);
            await using (transaction)
            {
                try
                {
                    var result = await operation(conn, transaction, cancellationToken);
                    return result;
                }
                catch
                {
                    await RollbackQuietlyAsync(transaction);
                    throw;
                }
            }
        }
        catch (SqliteException ex)
        {
            if (!IsUniqueViolation(ex) && !IsForeignKeyViolation(ex))
            {
                await ResetWriteConnectionLockedAsync();
            }

            return onSqliteError(ex);
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException && TransactionDropped(transaction))
        {
            await ResetWriteConnectionLockedAsync();
            return onError($"File catalog transaction ended externally: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ResetWriteConnectionLockedAsync();
            return onError($"File catalog I/O error: {ex.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<T> ReadAsync<T>(
        Func<SqliteConnection, CancellationToken, ValueTask<T>> operation,
        Func<string, T> onError,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            if (Volatile.Read(ref _initialized) == 0)
            {
                await InitializeAsync(cancellationToken);
            }

            await using var conn = new SqliteConnection(_readConnectionString);
            await conn.OpenAsync(cancellationToken);
            var handle = conn.Handle;
            if (handle is null || !ConfiguredReadHandles.TryGetValue(handle, out _))
            {
                await ExecuteNonQueryAsync(conn, null, ConnectionPragmas, cancellationToken);
                if (handle is not null)
                {
                    ConfiguredReadHandles.AddOrUpdate(handle, new StrongBox<int>(1));
                }
            }

            return await operation(conn, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return onError($"File catalog read error {ex.SqliteErrorCode}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return onError($"File catalog read I/O error: {ex.Message}");
        }
    }

    public async ValueTask<CatalogUnitOutcome> CheckpointAsync(CancellationToken cancellationToken, bool truncate = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return true;
            }

            var conn = await EnsureWriteConnectionLockedAsync(cancellationToken);
            if (!_autoVacuumChecked)
            {
                await EnsureIncrementalAutoVacuumAsync(conn, cancellationToken);
            }

            var shouldTruncate = truncate || ShouldTruncateWal();
            var sql = shouldTruncate
                ? "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA incremental_vacuum(1000);"
                : "PRAGMA wal_checkpoint(PASSIVE); PRAGMA incremental_vacuum(1000);";
            await ExecuteNonQueryAsync(conn, null, sql, cancellationToken);
            return true;
        }
        catch (SqliteException ex)
        {
            return new FileCatalogStorageError($"File catalog checkpoint error {ex.SqliteErrorCode}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileCatalogStorageError($"File catalog checkpoint I/O error: {ex.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _writeGate.Wait();
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            DisposeFastCommitStatements();
            if (_writeConnection is { } conn)
            {
                _writeConnection = null;
                conn.Dispose();
            }
        }
        finally
        {
            _writeGate.Release();
        }

        ClearReadPool();
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _writeGate.WaitAsync();
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            DisposeFastCommitStatements();
            if (_writeConnection is { } conn)
            {
                _writeConnection = null;
                await conn.DisposeAsync();
            }
        }
        finally
        {
            _writeGate.Release();
        }

        ClearReadPool();
    }

    private async ValueTask<SqliteConnection> EnsureWriteConnectionLockedAsync(CancellationToken cancellationToken)
    {
        if (_writeConnection is { } open)
        {
            return open;
        }

        if (Path.GetDirectoryName(DatabasePath) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }

        var isNew = !File.Exists(DatabasePath) || new FileInfo(DatabasePath).Length == 0;
        var conn = new SqliteConnection(_writeConnectionString);
        try
        {
            await conn.OpenAsync(cancellationToken);
            await ExecuteNonQueryAsync(conn, null, isNew ? CreateDatabasePragmas : ExistingDatabasePragmas, cancellationToken);
            await ExecuteNonQueryAsync(conn, null, ConnectionPragmas, cancellationToken);
            await ExecuteNonQueryAsync(conn, null, WriteOnlyPragmas, cancellationToken);
            await ExecuteNonQueryAsync(conn, null, SchemaSql, cancellationToken);
            await EnsureColumnsAsync(conn, cancellationToken);
            await ExecuteNonQueryAsync(conn, null, IndexSql, cancellationToken);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }

        _writeConnection = conn;
        Volatile.Write(ref _initialized, 1);
        return conn;
    }

    private static async ValueTask EnsureColumnsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        for (var i = 0; i < AddedColumns.Length; i++)
        {
            var (table, column, definition) = AddedColumns[i];
            if (!await HasColumnAsync(conn, table, column, cancellationToken))
            {
                await ExecuteNonQueryAsync(conn, null, $"ALTER TABLE {table} ADD COLUMN {column} {definition};", cancellationToken);
            }
        }
    }

    private static async ValueTask<bool> HasColumnAsync(SqliteConnection conn, string table, string column, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        cmd.CommandTimeout = CommandTimeoutSeconds;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask EnsureIncrementalAutoVacuumAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        if (await SqliteVacuumGuard.TryConvertOrVacuumAsync(
            conn,
            DatabasePath,
            runEvenIfIncremental: false,
            restoreTempStoreMemory: true,
            cancellationToken))
        {
            _autoVacuumChecked = true;
        }
    }

    private async ValueTask ResetWriteConnectionLockedAsync()
    {
        DisposeFastCommitStatements();
        if (_writeConnection is { } conn)
        {
            _writeConnection = null;
            await conn.DisposeAsync();
        }
    }

    private bool ShouldTruncateWal()
    {
        try
        {
            var wal = new FileInfo($"{DatabasePath}-wal");
            return wal.Exists && wal.Length >= WalTruncateThresholdBytes;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ClearReadPool()
    {
        using var conn = new SqliteConnection(_readConnectionString);
        SqliteConnection.ClearPool(conn);
    }

    private static async ValueTask ExecuteNonQueryAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.CommandTimeout = CommandTimeoutSeconds;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool TransactionDropped(SqliteTransaction? transaction)
    {
        if (transaction?.Connection is not { } connection || connection.Handle is not { } handle)
        {
            return false;
        }

        return raw.sqlite3_get_autocommit(handle) != 0;
    }

    private static async ValueTask RollbackQuietlyAsync(SqliteTransaction tx)
    {
        try
        {
            await tx.RollbackAsync();
        }
        catch (SqliteException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
}

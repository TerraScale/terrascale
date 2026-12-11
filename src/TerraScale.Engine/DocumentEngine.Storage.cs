using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public const string SystemDatabaseKey = "_system";

    public const string MaxHotDatabasesVariable = "TS_ENGINE_MAX_HOT_DBS";

    private const string DatabaseBootstrapSql = $"{SqliteAdapter.WalPragma}\n{SchemaCompiler.BootstrapSql}\n{SchemaCatalogCache.BootstrapSql}";

    public KeyedGatePool Gates => _gates;

    public HotDatabaseCache HotCache => _hot;

    public static int ReadMaxHotDatabases() => ReadPositiveIntVariable(MaxHotDatabasesVariable, HotDatabaseCache.DefaultCapacity);

    public bool SqliteCacheConfigured => _cacheConfigured;

    public int MaxDocumentBytes => _maxDocumentBytes;

    public static int ReadMaxDocumentBytes() => ReadPositiveIntVariable(MaxDocumentBytesVariable, DefaultMaxDocumentBytes);

    private static int ReadPositiveIntVariable(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : fallback;

    private static bool ConfigureSqliteCacheFromEnvironment()
    {
        var kilobytes = ReadPositiveIntVariable(SqliteCacheKbVariable, 0);
        if (kilobytes <= 0)
        {
            return false;
        }

        SqliteAdapter.ConfigureCacheSizeKb(kilobytes);
        return true;
    }

    private static SqliteStorageFailure InvalidDatabaseKey(string? databaseKey) =>
        new($"Database key '{databaseKey}' is invalid.");

    public bool DatabaseExists(string databaseKey) =>
        Identifiers.IsValidDatabaseKey(databaseKey) && (_hot.IsHot(databaseKey) || File.Exists(DatabasePath(databaseKey)));

    public IReadOnlyList<string> ListDatabaseKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in EnumerateDatabaseFiles())
        {
            keys.Add(file.DatabaseKey);
        }

        var sorted = keys.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    public IEnumerable<(string DatabaseKey, DateTime LastWriteUtc)> EnumerateDatabaseFiles()
    {
        if (!Directory.Exists(_dbsDirectory))
        {
            yield break;
        }

        foreach (var file in EnumerateDatabaseFilesIn(_dbsDirectory))
        {
            yield return file;
        }

        foreach (var level1 in Directory.EnumerateDirectories(_dbsDirectory))
        {
            if (!IsShardDirectory(level1))
            {
                continue;
            }

            foreach (var level2 in Directory.EnumerateDirectories(level1))
            {
                if (!IsShardDirectory(level2))
                {
                    continue;
                }

                foreach (var file in EnumerateDatabaseFilesIn(level2))
                {
                    yield return file;
                }
            }
        }
    }

    internal string ShardedDatabasePath(string databaseKey)
    {
        var safe = SafeFileName(databaseKey);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(safe), hash);
        var hex = Convert.ToHexStringLower(hash[..2]);
        return Path.Combine(_dbsDirectory, hex[..2], hex[2..4], $"{safe}.db");
    }

    internal string FlatDatabasePath(string databaseKey) =>
        Path.Combine(_dbsDirectory, $"{SafeFileName(databaseKey)}.db");

    public string ResolveDatabasePath(string databaseKey) => DatabasePath(databaseKey);

    private string DatabasePath(string databaseKey)
    {
        if (_hot.Peek(databaseKey) is { } slot)
        {
            return slot.Path;
        }

        if (string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            return FlatDatabasePath(databaseKey);
        }

        var sharded = ShardedDatabasePath(databaseKey);
        if (File.Exists(sharded))
        {
            return sharded;
        }

        var flat = FlatDatabasePath(databaseKey);
        return File.Exists(flat) ? flat : sharded;
    }

    private static string SafeFileName(string databaseKey) =>
        databaseKey.Replace('/', '_').Replace('\\', '_');

    private static bool IsShardDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == 2 && char.IsAsciiHexDigitLower(name[0]) && char.IsAsciiHexDigitLower(name[1]);
    }

    private static IEnumerable<(string DatabaseKey, DateTime LastWriteUtc)> EnumerateDatabaseFilesIn(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.db", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetExtension(path), ".db", StringComparison.Ordinal))
            {
                var walTime = File.GetLastWriteTimeUtc($"{path}-wal");
                var dbTime = File.GetLastWriteTimeUtc(path);
                yield return (Path.GetFileNameWithoutExtension(path), walTime > dbTime ? walTime : dbTime);
            }
        }
    }

    private async ValueTask<SqliteOpenOutcome> OpenAndBootstrapAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return InvalidDatabaseKey(databaseKey);
        }

        if (_hot.TryEnterReader(databaseKey) is { } slot)
        {
            return await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SqliteOpenOutcome> OpenAndBootstrapLockedAsync(string databaseKey, CancellationToken cancellationToken, bool hydratedHint = false)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return InvalidDatabaseKey(databaseKey);
        }

        if (_hot.TryEnterReader(databaseKey) is { } slot)
        {
            return await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        }

        var path = DatabasePath(databaseKey);
        var hydrated = hydratedHint;
        if (!File.Exists(path) && Volatile.Read(ref _coldHydrator) is { } hydrator)
        {
            var outcome = await HydrateLockedAsync(databaseKey, path, hydrator, cancellationToken).ConfigureAwait(false);
            var hydrateFailure = outcome switch
            {
                DbHydrated => null,
                DbNotInColdStore => null,
                StorageFailure failure => (SqliteStorageFailure?)new SqliteStorageFailure($"Cold database '{databaseKey}' could not be hydrated: {failure.Detail}"),
            };
            if (hydrateFailure is { } failed)
            {
                return failed;
            }

            hydrated = outcome switch
            {
                DbHydrated => true,
                DbNotInColdStore => false,
                StorageFailure => false,
            };
        }

        if (EnsureParentDirectory(path) is { } directoryFailure)
        {
            return directoryFailure;
        }

        var fresh = !File.Exists(path);
        var openOutcome = await SqliteAdapter.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await BootstrapConnectionAsync(conn, new PendingAdmission(databaseKey, path, hydrated, fresh), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static SqliteStorageFailure? EnsureParentDirectory(string path)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    private static async ValueTask<SqliteOpenOutcome> OpenTrackedAsync(DbLeaseSlot slot, CancellationToken cancellationToken)
    {
        SqliteOpenOutcome opened;
        try
        {
            opened = await SqliteAdapter.OpenPooledAsync(slot.ConnectionString, slot.Path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            slot.ExitReader();
            throw;
        }

        return opened switch
        {
            SqliteConnection conn => slot.Track(conn),
            SqliteBusy b => ExitReader(slot, b),
            SqliteStorageFailure f => ExitReader(slot, f),
        };
    }

    private static SqliteOpenOutcome ExitReader(DbLeaseSlot slot, SqliteOpenOutcome outcome)
    {
        slot.ExitReader();
        return outcome;
    }

    private async ValueTask<SqliteOpenOutcome> BootstrapConnectionAsync(
        SqliteConnection conn,
        PendingAdmission admission,
        CancellationToken cancellationToken)
    {
        var bootstrapSql = admission.Fresh ? $"{SqliteAdapter.NewDatabasePragma}\n{DatabaseBootstrapSql}" : DatabaseBootstrapSql;
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, bootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await BootstrapReplicationAsync(conn, admission, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private readonly record struct PendingAdmission(string DatabaseKey, string Path, bool Hydrated, bool Fresh);

    private async ValueTask<SqliteOpenOutcome> AdmitHotAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var epochRead = await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        return epochRead switch
        {
            long epoch => await AdmitWithEpochAsync(conn, admission, epoch).ConfigureAwait(false),
            StorageFailure failure => await DisposeAndFailAsync(conn, new SqliteStorageFailure($"Reading the restore epoch of '{admission.DatabaseKey}' failed: {failure.Detail}")).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> AdmitWithEpochAsync(SqliteConnection conn, PendingAdmission admission, long epoch)
    {
        DbLeaseSlot? admitted = null;
        var tracked = false;
        try
        {
            var evicted = new List<DbLeaseSlot>();
            admitted = _hot.Admit(admission.DatabaseKey, admission.Path, ApproximateDiskBytes(admission.Path), epoch, evicted);
            if (admission.Fresh)
            {
                admitted.SetDisplacedUniquesState(1);
            }
            admitted.Track(conn);
            tracked = true;
            ReleaseEvicted(evicted);
            RaiseDatabaseOpened(new DatabaseOpenedEvent(admission.DatabaseKey, admission.Hydrated));
            return conn;
        }
        catch
        {
            if (admitted is not null && !tracked)
            {
                admitted.ExitReader();
            }

            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private const int ExclusiveRetryMaxWaitMs = 2000;

    private const int ExclusiveRetryMaxDelayMs = 20;

    private readonly record struct ExclusiveSlot(bool Acquired, DbLeaseSlot? Slot, int ActiveReaders);

    private async ValueTask<ExclusiveSlot> BeginExclusiveAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var waitedMs = 0;
        var delayMs = 1;
        while (true)
        {
            if (_hot.TryBeginEvict(databaseKey, out var slot))
            {
                return new ExclusiveSlot(true, slot, 0);
            }

            if (waitedMs >= ExclusiveRetryMaxWaitMs)
            {
                return new ExclusiveSlot(false, null, slot?.ActiveReaders ?? 0);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), timeProvider, cancellationToken).ConfigureAwait(false);
            waitedMs += delayMs;
            delayMs = Math.Min(delayMs * 2, ExclusiveRetryMaxDelayMs);
        }
    }

    private void EndExclusive(ExclusiveSlot exclusive)
    {
        if (exclusive.Slot is { } slot)
        {
            _hot.CancelEvict(slot);
        }
    }

    private void ReleaseEvicted(List<DbLeaseSlot> evicted)
    {
        for (var i = 0; i < evicted.Count; i++)
        {
            var slot = evicted[i];
            slot.DrainOpenConnections();
            if (_hot.Peek(slot.DatabaseKey) is not { } current || ReferenceEquals(current, slot))
            {
                SqliteAdapter.ClearPool(slot.Path);
            }
        }
    }

    private static long ApproximateDiskBytes(string path)
    {
        try
        {
            var main = new FileInfo(path);
            var wal = new FileInfo($"{path}-wal");
            return (main.Exists ? main.Length : 0) + (wal.Exists ? wal.Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static async ValueTask<SqliteOpenOutcome> DisposeAndFailAsync(SqliteConnection conn, SqliteStorageFailure failure)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return failure;
    }

    private static async ValueTask<SqliteOpenOutcome> DisposeAndBusyAsync(SqliteConnection conn, SqliteBusy busy)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return busy;
    }

    internal readonly union LoadSchemasOutcome(Dictionary<string, CollectionDefinition>, StorageFailure);

    internal readonly union LoadCatalogOutcome(CompiledSchemaCatalog, StorageFailure);

    internal void InvalidateCatalog(string databaseKey)
    {
        if (_hot.Peek(databaseKey) is { } slot)
        {
            slot.InvalidateCatalog();
            SqliteAdapter.ClearCollectionStatements(slot.Path);
        }
    }

    internal ValueTask<LoadCatalogOutcome> LoadCatalogAsync(
        string databaseKey,
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken) =>
        LoadCatalogForSlotAsync(_hot.Peek(databaseKey), conn, transaction, cancellationToken);

    internal static ValueTask<LoadCatalogOutcome> LoadCatalogForSlotAsync(
        DbLeaseSlot? slot,
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (slot?.Catalog is { } cached)
        {
            return ValueTask.FromResult<LoadCatalogOutcome>(cached);
        }

        return LoadCatalogSlowAsync(slot, conn, transaction, cancellationToken);
    }

    private static async ValueTask<LoadCatalogOutcome> LoadCatalogSlowAsync(
        DbLeaseSlot? slot,
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogSnapshotAsync(conn, transaction, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas => CacheCatalog(slot, schemas),
            StorageFailure f => f,
        };
    }

    private static CompiledSchemaCatalog CacheCatalog(DbLeaseSlot? slot, Dictionary<string, CollectionDefinition> schemas)
    {
        var catalog = CompiledSchemaCatalog.Build(schemas);
        slot?.SetCatalog(catalog);
        return catalog;
    }

    internal static async ValueTask<LoadSchemasOutcome> LoadSchemasAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var token = await SqliteAdapter.QueryAsync(
            conn,
            transaction,
            SchemaCatalogCache.TokenSql,
            [],
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);

        return token switch
        {
            IReadOnlyList<string> found when found.Count == 1 && SchemaCatalogCache.TryGet(conn.DataSource, found[0]) is { } cached => cached,
            IReadOnlyList<string> => await LoadCatalogSnapshotAsync(conn, transaction, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<LoadSchemasOutcome> LoadCatalogSnapshotAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var query = await SqliteAdapter.QueryAsync(
            conn,
            transaction,
            SchemaCatalogCache.SnapshotSql,
            [],
            static reader => new CatalogRow(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2)),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<CatalogRow> rows => ParseCatalogRows(conn.DataSource, rows),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static LoadSchemasOutcome ParseCatalogRows(string databasePath, IReadOnlyList<CatalogRow> rows)
    {
        var map = new Dictionary<string, CollectionDefinition>(rows.Count, StringComparer.Ordinal);
        string? token = null;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == SchemaCatalogCache.TokenRow)
            {
                token = rows[i].Value;
                continue;
            }

            var parsed = EngineJson.ParseSchema(rows[i].Value);
            var err = parsed switch
            {
                CollectionDefinition def => AddSchema(map, def),
                JsonParseFailed f => (StorageFailure?)new StorageFailure($"Corrupt schema for '{rows[i].Name}': {f.Message}"),
            };
            if (err is { } failure)
            {
                return failure;
            }
        }

        if (token is not null)
        {
            SchemaCatalogCache.Store(databasePath, new CatalogSnapshot(token, map));
        }

        return map;
    }

    private static StorageFailure? AddSchema(Dictionary<string, CollectionDefinition> map, CollectionDefinition def)
    {
        map[def.Name] = def;
        return null;
    }

    private readonly union FetchSingleOutcome(StoredDocument, DocumentNotFound, StorageFailure);

    private readonly record struct VersionAndRowid(DateTimeOffset UpdatedAt, long Rowid);

    private readonly union FetchVersionAndRowidOutcome(VersionAndRowid, DocumentNotFound, StorageFailure);

    private static ValueTask<FetchSingleOutcome> FetchSingleAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CompiledCollection compiled,
        string id,
        CancellationToken cancellationToken)
    {
        _ = tx;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(FetchSingleSync(conn, compiled, id));
    }

    private static FetchSingleOutcome FetchSingleSync(
        SqliteConnection conn,
        CompiledCollection compiled,
        string id)
    {
        var db = SqliteRaw.GetHandle(conn);
        return FetchSingleSync(db, SqliteAdapter.GetPooledHandleState(db), compiled, id);
    }

    private static FetchSingleOutcome FetchSingleSync(
        sqlite3 db,
        RawHandleState? state,
        CompiledCollection compiled,
        string id)
    {
        if (SqliteRaw.RentStatement(db, state, compiled.SelectByIdPositionalSql, out var lease, skipClearBindings: true) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            if (lease.StmtPtr != 0)
            {
                return FetchSingleNative(db, compiled, id, stmt, lease.StmtPtr, out healthy, out wasReset);
            }
            if (NativeSqlite.IsAvailable)
            {
                var added = false;
                try
                {
                    stmt.DangerousAddRef(ref added);
                    return FetchSingleNative(db, compiled, id, stmt, stmt.DangerousGetHandle(), out healthy, out wasReset);
                }
                finally
                {
                    if (added) { stmt.DangerousRelease(); }
                }
            }

            raw.sqlite3_bind_text(stmt, 1, id);
            var fallbackRc = raw.sqlite3_step(stmt);
            if (fallbackRc == raw.SQLITE_ROW)
            {
                var doc = DocumentCodec.ReadRowRaw(compiled, stmt);
                healthy = true;
                return doc;
            }
            if (fallbackRc == raw.SQLITE_DONE)
            {
                healthy = true;
                return new DocumentNotFound(compiled.Schema.Name, id);
            }

            return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, fallbackRc)));
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FetchSingleOutcome FetchSingleNative(
        sqlite3 db,
        CompiledCollection compiled,
        string id,
        sqlite3_stmt stmt,
        nint pStmt,
        out bool healthy,
        out bool wasReset)
    {
        healthy = false;
        wasReset = false;
        NativeSqlite.BindText(pStmt, 1, id);
        var rc = NativeSqlite.Step(pStmt);
        if (rc == raw.SQLITE_ROW)
        {
            var doc = DocumentCodec.ReadRowRaw(compiled, stmt, pStmt);
            wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
            healthy = true;
            return doc;
        }
        if (rc == raw.SQLITE_DONE)
        {
            wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
            healthy = true;
            return new DocumentNotFound(compiled.Schema.Name, id);
        }

        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private static ValueTask<FetchSingleOutcome> FetchSingleProjectedAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CompiledCollection compiled,
        ProjectedSelectPlan plan,
        string id,
        CancellationToken cancellationToken)
    {
        _ = tx;
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(conn);
        var selectCols = DocumentCodec.BuildProjectedSelectColumns(plan, "t0");
        var sql = $"SELECT {selectCols} FROM {compiled.QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;";
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return ValueTask.FromResult<FetchSingleOutcome>(new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var doc = DocumentCodec.ReadProjectedRowRaw(plan, stmt);
                healthy = true;
                return ValueTask.FromResult<FetchSingleOutcome>(doc);
            }
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return ValueTask.FromResult<FetchSingleOutcome>(new DocumentNotFound(compiled.Schema.Name, id));
            }

            return ValueTask.FromResult<FetchSingleOutcome>(new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))));
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static ValueTask<FetchVersionAndRowidOutcome> FetchVersionAndRowidAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CompiledCollection compiled,
        string id,
        CancellationToken cancellationToken)
    {
        _ = tx;
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, compiled.SelectVersionAndRowidPositionalSql, out var lease) is { } prepErr)
        {
            return ValueTask.FromResult<FetchVersionAndRowidOutcome>(new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var updatedAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 0));
                var rowid = raw.sqlite3_column_int64(stmt, 1);
                healthy = true;
                return ValueTask.FromResult<FetchVersionAndRowidOutcome>(new VersionAndRowid(updatedAt, rowid));
            }
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return ValueTask.FromResult<FetchVersionAndRowidOutcome>(new DocumentNotFound(compiled.Schema.Name, id));
            }

            return ValueTask.FromResult<FetchVersionAndRowidOutcome>(new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))));
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static async ValueTask<FetchSingleOutcome> FetchSingleAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var query = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {selectCols} FROM {table} t0 WHERE t0.id = @id LIMIT 1;",
            [("@id", id)],
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<StoredDocument> rows when rows.Count > 0 => rows[0],
            IReadOnlyList<StoredDocument> => new DocumentNotFound(schema.Name, id),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private void RemoveLocalDatabaseFiles(string databaseKey, HotState finalState)
    {
        var slot = _hot.Remove(databaseKey, finalState);
        if (slot is not null)
        {
            slot.DrainOpenConnections();
            DeleteDatabaseFileSet(slot.Path);
        }

        DeleteDatabaseFileSet(FlatDatabasePath(databaseKey));
        if (!string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            DeleteDatabaseFileSet(ShardedDatabasePath(databaseKey));
        }
    }

    private static void DeleteDatabaseFileSet(string path)
    {
        SqliteAdapter.ClearPool(path);
        DeleteFileIfExists(path);
        DeleteFileIfExists($"{path}-wal");
        DeleteFileIfExists($"{path}-shm");
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

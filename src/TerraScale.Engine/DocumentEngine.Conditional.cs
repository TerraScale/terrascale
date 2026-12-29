using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct PreconditionFailed(string Collection, string Id, DateTimeOffset CurrentUpdatedAt);

public readonly union ConditionalWriteOutcome(
    StoredDocument,
    CollectionNotFound,
    DocumentNotFound,
    PreconditionFailed,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public readonly union ConditionalDeleteOutcome(
    DocumentDeleted,
    CollectionNotFound,
    DocumentNotFound,
    PreconditionFailed,
    EngineValidationFailure,
    ForeignKeyFailure,
    StorageFailure);

public readonly union ConditionalTransactionOutcome(
    TransactionResponse,
    CollectionNotFound,
    DocumentNotFound,
    PreconditionFailed,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public sealed record DatabaseStorageInfo(
    string DatabaseKey,
    string Tier,
    bool Hot,
    long LocalBytes,
    int CollectionCount,
    long LastSeq,
    long MaxHlc,
    long RestoreEpoch,
    long TombstoneHlc);

public readonly union DatabaseStorageInfoOutcome(DatabaseStorageInfo, StorageFailure);

public sealed partial class DocumentEngine
{
    private readonly union ExpectedVersionOutcome(DateTimeOffset, EngineValidationFailure);

    private readonly union PreconditionCheck(StoredDocument, DocumentNotFound, PreconditionFailed, StorageFailure);

    private ValueTask<ConditionalWriteOutcome> UpdateDocumentConditionalCoreAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        string? expectedUpdatedAt,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<ConditionalWriteOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        var expected = ParseExpectedVersion(expectedUpdatedAt);
        if (expected is EngineValidationFailure invalid) { return ValueTask.FromResult<ConditionalWriteOutcome>(invalid); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<ConditionalWriteOutcome>(cancellationToken); }
        if (partial && TryConditionalUpdateRawFast(databaseKey, collectionName, id, payload, expected, cancellationToken, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }
        return UpdateDocumentConditionalSlowAsync(databaseKey, collectionName, id, payload, partial, expected, cancellationToken);
    }

    private async ValueTask<ConditionalWriteOutcome> UpdateDocumentConditionalSlowAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        ConditionalWriteOutcome? outcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (partial && !cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try
                {
                    if (TryConditionalUpdateRawWithSlot(slot, databaseKey, collectionName, id, payload, expected, ref deferredCommits, cancellationToken, out var rawOutcome))
                    {
                        outcome = rawOutcome;
                    }
                }
                finally { slot.ExitReader(); }
            }

            if (outcome is null)
            {
                if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        outcome = await RunConditionalUpdateAsync(hot.Connection, databaseKey, collectionName, id, payload, partial, expected, cancellationToken, disposeConnection: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                    outcome = openOutcome switch
                    {
                        DatabaseAbsent => new CollectionNotFound(collectionName),
                        SqliteConnection conn => await RunConditionalUpdateAsync(conn, databaseKey, collectionName, id, payload, partial, expected, cancellationToken, disposeConnection: true).ConfigureAwait(false),
                        SqliteBusy b => StorageFailure.Busy(b.Detail),
                        SqliteStorageFailure f => new StorageFailure(f.Detail),
                    };
                }
            }
        }

        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return outcome.Value;
    }

    private ValueTask<ConditionalDeleteOutcome> DeleteDocumentConditionalCoreAsync(
        string databaseKey,
        string collectionName,
        string id,
        string? expectedUpdatedAt,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<ConditionalDeleteOutcome>(new DocumentNotFound(collectionName, id ?? string.Empty)); }
        var expected = ParseExpectedVersion(expectedUpdatedAt);
        if (expected is EngineValidationFailure invalid) { return ValueTask.FromResult<ConditionalDeleteOutcome>(invalid); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<ConditionalDeleteOutcome>(cancellationToken); }
        if (TryConditionalDeleteRawFast(databaseKey, collectionName, id, expected, cancellationToken, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }
        return DeleteDocumentConditionalSlowAsync(databaseKey, collectionName, id, expected, cancellationToken);
    }

    private async ValueTask<ConditionalDeleteOutcome> DeleteDocumentConditionalSlowAsync(
        string databaseKey,
        string collectionName,
        string id,
        ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        ConditionalDeleteOutcome? outcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try
                {
                    if (TryConditionalDeleteRawWithSlot(slot, databaseKey, collectionName, id, expected, ref deferredCommits, cancellationToken, out var rawOutcome))
                    {
                        outcome = rawOutcome;
                    }
                }
                finally { slot.ExitReader(); }
            }

            if (outcome is null)
            {
                if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        outcome = await RunConditionalDeleteAsync(hot.Connection, databaseKey, collectionName, id, expected, cancellationToken, disposeConnection: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                    outcome = openOutcome switch
                    {
                        DatabaseAbsent => new CollectionNotFound(collectionName),
                        SqliteConnection conn => await RunConditionalDeleteAsync(conn, databaseKey, collectionName, id, expected, cancellationToken, disposeConnection: true).ConfigureAwait(false),
                        SqliteBusy b => StorageFailure.Busy(b.Detail),
                        SqliteStorageFailure f => new StorageFailure(f.Detail),
                    };
                }
            }
        }

        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return outcome.Value;
    }

    private async ValueTask<TransactionOutcome> ExecuteTransactionOperationsAsync(
        SqliteConnection conn,
        string databaseKey,
        TransactionRequest request,
        CompiledSchemaCatalog catalog,
        TransactionTrace? trace,
        CancellationToken cancellationToken) =>
        await ExecuteTransactionOperationsAsync(conn, databaseKey, request, catalog, trace?.Guards, trace, cancellationToken).ConfigureAwait(false) switch
        {
            TransactionResponse response => response,
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            EngineValidationFailure v => v,
            UniqueConstraintFailure u => u,
            ForeignKeyFailure fk => fk,
            StorageFailure f => f,
            PreconditionFailed unmet => RefuseUnmetGuard(trace, unmet),
        };

    private async ValueTask<ConditionalTransactionOutcome> ExecuteTransactionConditionalCoreAsync(
        string databaseKey,
        TransactionRequest request,
        IReadOnlyList<string?> expectedUpdatedAt,
        CancellationToken cancellationToken = default)
    {
        if (request.Operations is null || request.Operations.Count == 0)
        {
            return new EngineValidationFailure("Transaction must contain at least one operation.");
        }

        if (request.Operations.Count > MaxTransactionOperations)
        {
            return new EngineValidationFailure($"Transaction cannot contain more than {MaxTransactionOperations} operations.");
        }

        if (expectedUpdatedAt is null || expectedUpdatedAt.Count != request.Operations.Count)
        {
            return new EngineValidationFailure("Supply one expected version per transaction operation.");
        }

        var expected = new DateTimeOffset?[expectedUpdatedAt.Count];
        for (var i = 0; i < expected.Length; i++)
        {
            var parsed = ParseExpectedVersion(expectedUpdatedAt[i]);
            if (parsed is EngineValidationFailure invalid)
            {
                return invalid;
            }

            if (parsed is DateTimeOffset at)
            {
                if (request.Operations[i] is not { Id: { } id } || !Identifiers.IsValidDocumentId(id))
                {
                    return new EngineValidationFailure($"Operation {i} needs a valid document id to check its expected version.");
                }

                expected[i] = at;
            }
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
        {
            using (hot)
            {
                if (hot.Slot.Catalog is { } fastCatalog)
                {
                    return await ExecuteTransactionOperationsAsync(hot.Connection, databaseKey, request, fastCatalog, expected, trace: null, cancellationToken).ConfigureAwait(false);
                }

                var catalogOutcome = await LoadCatalogAsync(databaseKey, hot.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
                return catalogOutcome switch
                {
                    StorageFailure f => f,
                    CompiledSchemaCatalog catalog => await ExecuteTransactionOperationsAsync(hot.Connection, databaseKey, request, catalog, expected, trace: null, cancellationToken).ConfigureAwait(false),
                };
            }
        }

        var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunConditionalTransactionAsync(connScope, databaseKey, request, expected, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ConditionalTransactionOutcome> RunConditionalTransactionAsync(
        HotConnectionScope connScope,
        string databaseKey,
        TransactionRequest request,
        IReadOnlyList<DateTimeOffset?> expected,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog => await ExecuteTransactionOperationsAsync(conn, databaseKey, request, catalog, expected, trace: null, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private ConditionalTransactionOutcome? CheckTransactionPreconditions(
        SqliteConnection conn,
        string databaseKey,
        TransactionRequest request,
        CompiledSchemaCatalog catalog,
        IReadOnlyList<DateTimeOffset?> expected,
        TransactionTrace? trace,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i] is not { } want)
            {
                continue;
            }

            trace?.Reach(i);
            var op = request.Operations[i];
            if (op?.Collection is not { } collection || op.Id is not { } id)
            {
                return new EngineValidationFailure($"Operation {i} needs a collection and document id to check its expected version.");
            }

            if (!catalog.TryGetCollection(collection, out var compiled))
            {
                return new CollectionNotFound(collection);
            }

            var fetched = FetchVersionAndRowidRaw(conn, compiled, id, cancellationToken);
            if (fetched is not VersionAndRowid current)
            {
                return fetched switch
                {
                    DocumentNotFound dnf => dnf,
                    StorageFailure f => f,
                    VersionAndRowid => new StorageFailure("Precondition check ended in an inconsistent state."),
                };
            }

            ObserveWriteTimestamp(databaseKey, current.UpdatedAt);
            if (!MatchesUpdatedAt(current.UpdatedAt, want))
            {
                return new PreconditionFailed(compiled.Schema.Name, id, current.UpdatedAt);
            }
        }

        return null;
    }

    private static ConditionalTransactionOutcome Widen(TransactionOutcome outcome) => outcome switch
    {
        TransactionResponse response => response,
        CollectionNotFound nf => nf,
        DocumentNotFound dnf => dnf,
        EngineValidationFailure v => v,
        UniqueConstraintFailure u => u,
        ForeignKeyFailure fk => fk,
        StorageFailure f => f,
    };

    public async ValueTask<DatabaseStorageInfoOutcome> GetDatabaseStorageInfoAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        var tombstone = await GetTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var tombstoneHlc = tombstone switch
        {
            long hlc => hlc,
            StorageFailure => 0L,
        };
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseStorageInfo(databaseKey, "cold", false, 0, 0, 0, 0, 0, tombstoneHlc);
        }

        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var lease))
        {
            using (lease)
            {
                return await ReadDatabaseStorageInfoAsync(lease.Connection, databaseKey, true, tombstoneHlc, cancellationToken).ConfigureAwait(false);
            }
        }

        var hot = _hot.IsHot(databaseKey);
        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => new DatabaseStorageInfo(databaseKey, "cold", false, 0, 0, 0, 0, 0, tombstoneHlc),
            SqliteConnection conn => await ReadAndCloseAsync(conn, databaseKey, hot, tombstoneHlc, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DatabaseStorageInfoOutcome> ReadAndCloseAsync(
        SqliteConnection conn,
        string databaseKey,
        bool hot,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadDatabaseStorageInfoAsync(conn, databaseKey, hot, tombstoneHlc, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct StorageStats(int CollectionCount, long LastSeq, long MaxHlc, string Epoch);

    private static async ValueTask<DatabaseStorageInfoOutcome> ReadDatabaseStorageInfoAsync(
        SqliteConnection conn,
        string databaseKey,
        bool hot,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT (SELECT COUNT(*) FROM _ts_collections),
                   (SELECT COALESCE(MAX(seq), 0) FROM _ts_oplog),
                   (SELECT COALESCE(MAX(hlc), 0) FROM _ts_oplog),
                   COALESCE((SELECT value FROM _ts_meta WHERE key = @epoch LIMIT 1), '0');
            """;
        var rows = await SqliteAdapter.QueryAsync(conn, null, sql, [("@epoch", RestoreEpochMetaKey)],
            static r => new StorageStats(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3)), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<StorageStats> found when found is [var stats] && long.TryParse(stats.Epoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
                => new DatabaseStorageInfo(databaseKey, hot ? "hot" : "local", hot, ApproximateDiskBytes(conn.DataSource),
                    stats.CollectionCount, stats.LastSeq, stats.MaxHlc, epoch, tombstoneHlc),
            IReadOnlyList<StorageStats> => new StorageFailure($"Meta value '{RestoreEpochMetaKey}' is not an integer."),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static ExpectedVersionOutcome? ParseExpectedVersion(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        trimmed = trimmed.Trim('"');
        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : new EngineValidationFailure("expectedUpdatedAt / If-Match must be the document's ISO-8601 updatedAt value.");
    }

    private async ValueTask<ConditionalWriteOutcome> RunConditionalUpdateAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken,
        bool disposeConnection = true)
    {
        try
        {
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure) { return loadFailure; }
            if (loaded is not CompiledSchemaCatalog catalog || !catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused)) { return refused; }

            await using var tx = opened;
            var slot = _hot.Peek(databaseKey);
            var check = CheckPreconditionInTransaction(conn, compiled, id, expected, cancellationToken);
            if (check is not StoredDocument existing)
            {
                if (check is PreconditionFailed failed) { ObserveWriteTimestamp(databaseKey, failed.CurrentUpdatedAt); }
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return check switch
                {
                    DocumentNotFound dnf => dnf,
                    PreconditionFailed pf => pf,
                    StorageFailure f => f,
                    StoredDocument => new StorageFailure("Precondition check ended in an inconsistent state."),
                };
            }

            var written = await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, payload, partial, existing, cancellationToken, databaseKey).ConfigureAwait(false);
            var committed = await CommitWriteAsync(conn, tx, databaseKey, compiled.Schema.Name, OpLogKinds.DocumentUpdate, written, cancellationToken).ConfigureAwait(false);
            return WidenWriteOutcome(committed);
        }
        finally { if (disposeConnection) { await conn.DisposeAsync().ConfigureAwait(false); } }
    }

    private async ValueTask<ConditionalDeleteOutcome> RunConditionalDeleteAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string id,
        ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken,
        bool disposeConnection = true)
    {
        try
        {
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure) { return loadFailure; }
            if (loaded is not CompiledSchemaCatalog catalog || !catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused)) { return refused; }

            await using var tx = opened;
            var slot = _hot.Peek(databaseKey);
            var fetched = FetchVersionAndRowidRaw(conn, compiled, id, cancellationToken);
            if (fetched is not VersionAndRowid versionRow)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return fetched switch
                {
                    DocumentNotFound dnf => dnf,
                    StorageFailure f => f,
                    VersionAndRowid => new StorageFailure("Precondition check ended in an inconsistent state."),
                };
            }

            ObserveWriteTimestamp(databaseKey, versionRow.UpdatedAt);
            if (expected is DateTimeOffset want && !MatchesUpdatedAt(versionRow.UpdatedAt, want))
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new PreconditionFailed(compiled.Schema.Name, id, versionRow.UpdatedAt);
            }

            var deleteHlc = Clock.Next();
            var deleted = await DeleteInTransactionAsync(conn, tx, slot, catalog, compiled, id, deleteHlc, cancellationToken, knownRowid: versionRow.Rowid, databaseKey: databaseKey).ConfigureAwait(false);
            if (deleted is not DocumentDeleted done)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return deleted switch
                {
                    CollectionNotFound nf => nf,
                    DocumentNotFound dnf => dnf,
                    ForeignKeyFailure fk => fk,
                    StorageFailure f => f,
                    DocumentDeleted d => d,
                };
            }

            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, [DocumentDeleteOp(compiled.Schema.Name, done, deleteHlc)], cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int => done,
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally { if (disposeConnection) { await conn.DisposeAsync().ConfigureAwait(false); } }
    }

    private static PreconditionCheck CheckPreconditionInTransaction(
        SqliteConnection conn,
        CompiledCollection compiled,
        string id,
        ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, compiled.SelectByIdPositionalSql, out var lease) is { } prepErr)
        {
            return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return new DocumentNotFound(compiled.Schema.Name, id);
            }
            if (rc != raw.SQLITE_ROW)
            {
                var mapped = SqliteRaw.MapError(db, rc);
                return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            }

            var updatedAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2));
            if (expected is DateTimeOffset want && !MatchesUpdatedAt(updatedAt, want))
            {
                healthy = true;
                return new PreconditionFailed(compiled.Schema.Name, id, updatedAt);
            }

            var doc = DocumentCodec.ReadRowRaw(compiled.Schema, stmt);
            healthy = true;
            return doc;
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static FetchVersionAndRowidOutcome FetchVersionAndRowidRaw(SqliteConnection conn, CompiledCollection compiled, string id, CancellationToken cancellationToken)
    {
        var db = SqliteRaw.GetHandle(conn);
        return FetchVersionAndRowidRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, id, cancellationToken);
    }

    private static FetchVersionAndRowidOutcome FetchVersionAndRowidRaw(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.SelectVersionAndRowidPositionalSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr)
            {
                return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
            }
            var healthy = false;
            try
            {
                int rc;
                if (pStmt != 0)
                {
                    Span<byte> idBuf = stackalloc byte[128];
                    if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                    else { NativeSqlite.BindText(pStmt, 1, id); }
                    rc = state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt);
                    if (rc == raw.SQLITE_ROW) { var res = new VersionAndRowid(QueryCompiler.ParseTimestampUtf8(NativeSqlite.ColumnBlobSpan(pStmt, 0)), NativeSqlite.ColumnInt64(pStmt, 1)); healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return res; }
                    if (rc == raw.SQLITE_DONE) { healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return new DocumentNotFound(compiled.Schema.Name, id); }
                }
                else
                {
                    raw.sqlite3_bind_text(stmt, 1, id);
                    rc = raw.sqlite3_step(stmt);
                    if (rc == raw.SQLITE_ROW) { var res = new VersionAndRowid(QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 0)), raw.sqlite3_column_int64(stmt, 1)); healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return res; }
                    if (rc == raw.SQLITE_DONE) { healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return new DocumentNotFound(compiled.Schema.Name, id); }
                }
                var mapped = SqliteRaw.MapError(db, rc);
                return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            }
            finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, compiled.SelectVersionAndRowidPositionalSql); } }
        }

        if (SqliteRaw.RentStatement(db, state, compiled.SelectVersionAndRowidPositionalSql, out var lease) is { } rentErr)
        {
            return rentErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(rentErr));
        }
        var rentHealthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW) { var res = new VersionAndRowid(QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 0)), raw.sqlite3_column_int64(stmt, 1)); rentHealthy = true; return res; }
            if (rc == raw.SQLITE_DONE) { rentHealthy = true; return new DocumentNotFound(compiled.Schema.Name, id); }
            var mapped = SqliteRaw.MapError(db, rc);
            return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
        }
        finally { lease.Return(rentHealthy); }
    }

    private static bool MatchesUpdatedAt(DateTimeOffset current, DateTimeOffset expected) =>
        current == expected;

    private DateTimeOffset NextWriteTimestamp(string? databaseKey, sqlite3 db)
    {
        var wallTicks = timeProvider.GetUtcNow().UtcTicks;
        if (databaseKey is null)
        {
            return new DateTimeOffset(wallTicks, TimeSpan.Zero);
        }

        var clock = _hot.GetWriteClock(databaseKey);
        if (!clock.IsSeeded)
        {
            SeedWriteClockFromOpLog(clock, db);
        }

        return new DateTimeOffset(clock.NextUtcTicks(wallTicks), TimeSpan.Zero);
    }

    private void ObserveWriteTimestamp(string? databaseKey, DateTimeOffset timestamp)
    {
        if (databaseKey is not null)
        {
            _hot.GetWriteClock(databaseKey).ObserveUtcTicks(timestamp.UtcTicks);
        }
    }

    private static void SeedWriteClockFromOpLog(WriteClockCell clock, sqlite3 db)
    {
        if (!clock.TryMarkSeeded())
        {
            return;
        }

        if (SqliteRaw.RentStatement(db, "SELECT created_at FROM _ts_oplog ORDER BY seq DESC LIMIT 1;", out var lease) is not null)
        {
            return;
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var span = raw.sqlite3_column_blob(stmt, 0);
                if (!span.IsEmpty)
                {
                    clock.ObserveUtcTicks(QueryCompiler.ParseTimestampUtf8(span).UtcTicks);
                }

                healthy = true;
            }
            else if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
            }
        }
        finally
        {
            lease.Return(healthy);
        }
    }
}

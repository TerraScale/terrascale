using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int CutPage = 100;

    private const string CutNumberingSql = "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = '_ts_oplog'), 0);";

    private const string ContinueNumberingSql = """
        INSERT INTO sqlite_sequence (name, seq) SELECT '_ts_oplog', 0 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '_ts_oplog');
        UPDATE sqlite_sequence SET seq = MAX(seq, @seq) WHERE name = '_ts_oplog';
        """;

    private const string CopiedQueuesKnownSql = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_ts_queue_copied');";

    private const string QueuesCopiedSinceSql = "SELECT EXISTS (SELECT 1 FROM _ts_queue_copied WHERE hlc > @cut);";

    private const string QueuesTidiedSinceSql = $"""
        SELECT EXISTS (SELECT 1 FROM _ts_meta WHERE key = '{QueueCompactedThroughMetaKey}' AND CAST(value AS INTEGER) > 0)
           AND (EXISTS (SELECT 1 FROM _ts_superseded_bookmarks WHERE hlc > @cut)
                OR EXISTS (SELECT 1 FROM _ts_meta WHERE key = '{BookmarksPrunedBelowMetaKey}' AND CAST(value AS INTEGER) > @cut));
        """;

    private const string NewerChangesSql = """
        SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin
        FROM _ts_oplog
        WHERE hlc > @cut AND (superseded = 0 OR doc_id IS NULL) AND (hlc, seq) > (@hlc, @seq)
        ORDER BY hlc, seq LIMIT @limit;
        """;

    private const string NewerWaitingSql = """
        SELECT place, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin FROM (
            SELECT rowid * 2 AS place, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin
            FROM _ts_deferred_ops WHERE hlc > @cut
            UNION ALL
            SELECT rowid * 2 + 1, op_id, COALESCE(origin_node, ''), hlc, COALESCE(kind, ''), COALESCE(collection, ''), doc_id, COALESCE(payload, ''), COALESCE(created_at, first_attempt_at), epoch_hlc, epoch_origin
            FROM _ts_dead_letters WHERE hlc > @cut AND reason_code = @invalid AND op_id <> '')
        WHERE (hlc, place) > (@hlc, @seq)
        ORDER BY hlc, place LIMIT @limit;
        """;

    private const string LostByCutSql = """
        SELECT v.collection FROM before_cut._ts_doc_versions v
        WHERE v.hlc > @cut AND v.deleted = 0
          AND NOT EXISTS (
            SELECT 1 FROM main._ts_doc_versions n
            WHERE n.collection = v.collection AND n.doc_id = v.doc_id AND n.hlc = v.hlc AND n.origin_node = v.origin_node AND n.deleted = 0)
          AND NOT EXISTS (
            SELECT 1 FROM main._ts_deferred_ops d
            WHERE d.collection = v.collection AND d.doc_id = v.doc_id AND d.hlc = v.hlc AND d.origin_node = v.origin_node)
        LIMIT 1;
        """;

    private const string RevivedByCutSql = """
        SELECT n.collection FROM main._ts_doc_versions n
        WHERE n.deleted = 0
          AND EXISTS (
            SELECT 1 FROM before_cut._ts_doc_versions v
            WHERE v.collection = n.collection AND v.doc_id = n.doc_id AND (v.hlc, v.origin_node) > (n.hlc, n.origin_node))
        LIMIT 1;
        """;

    private readonly record struct CutNotSafe(string Word, string Reason);

    private readonly record struct CutMade(long LastSeq);

    private readonly union CutOutcome(CutMade, CutNotSafe, StorageFailure);

    private readonly record struct CutPlaced(int Changes);

    private readonly union CutStepOutcome(CutPlaced, CutNotSafe, StorageFailure);

    private async ValueTask<CutOutcome> CutAtDeletionAsync(string databaseKey, string path, long cut, CancellationToken cancellationToken)
    {
        if (await KeepsOwnerOrderAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            return new CutNotSafe("one_server_decides", "Writes of this database are decided by one server.");
        }

        var beside = $"{path}.restore-{Guid.NewGuid():N}.tmp";
        try
        {
            var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
            if (opened is not SqliteConnection before)
            {
                return CutReadFailure(opened);
            }

            var numbering = 0L;
            await using (before)
            {
                var built = await BuildCutAsync(before, beside, cut, cancellationToken).ConfigureAwait(false);
                switch (built)
                {
                    case CutMade made:
                        numbering = made.LastSeq;
                        break;
                    case CutNotSafe unsafeCut:
                        return unsafeCut;
                    case StorageFailure failure:
                        return failure;
                }
            }

            if (await CompareCutAsync(path, beside, cut, cancellationToken).ConfigureAwait(false) is { } different)
            {
                return different switch
                {
                    CutPlaced => new StorageFailure("The comparison of the shortened database ended without a result."),
                    CutNotSafe unsafeCut => unsafeCut,
                    StorageFailure failure => failure,
                };
            }

            await RegisterBeforeFirstParkAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            LeaveHotForCut(databaseKey, path);
            return await SqliteAdapter.RestoreFromFileAsync(beside, path, cancellationToken, prepareTarget: null, consumeSource: true).ConfigureAwait(false) switch
            {
                SqliteRestoreCompleted => new CutMade(numbering),
                SqliteBusy busy => StorageFailure.Busy(busy.Detail),
                SqliteStorageFailure failure => new StorageFailure(failure.Detail),
            };
        }
        finally
        {
            DeleteFileIfExists(beside);
            DeleteFileIfExists($"{beside}-journal");
            DeleteFileIfExists($"{beside}-wal");
            DeleteFileIfExists($"{beside}-shm");
        }
    }

    private void LeaveHotForCut(string databaseKey, string path)
    {
        _openingBytes.TryRemove(databaseKey, out _);
        if (_hot.Remove(databaseKey, HotState.Unknown) is { } slot)
        {
            slot.DrainLivePool();
            if (slot.TakePinnedGate() is { } gate)
            {
                _gates.UnpinEntry(databaseKey, gate);
            }
        }

        SchemaCatalogCache.Evict(databaseKey);
        SchemaCatalogCache.Evict(path);
        SqliteAdapter.ClearPool(path);
        BumpDatabaseWriteEpoch(databaseKey);
    }

    private static StorageFailure CutReadFailure(SqliteOpenOutcome opened) => opened switch
    {
        SqliteConnection => new StorageFailure("The database could not be opened."),
        SqliteBusy busy => StorageFailure.Busy(busy.Detail),
        SqliteStorageFailure failure => new StorageFailure(failure.Detail),
    };

    private async ValueTask<CutOutcome> BuildCutAsync(SqliteConnection before, string beside, long cut, CancellationToken cancellationToken)
    {
        switch (await QueueChangesAreGoneAsync(before, cut, cancellationToken).ConfigureAwait(false))
        {
            case true:
                return new CutNotSafe("queue_changes_gone", "Queue changes newer than the deletion are no longer listed one by one here.");
            case StorageFailure unknown:
                return unknown;
            case false:
                break;
        }

        var numbered = await ReadNumberingAsync(before, cancellationToken).ConfigureAwait(false);
        if (numbered is not CutMade { LastSeq: var numbering })
        {
            return numbered;
        }

        try
        {
            await File.Create(beside).DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new StorageFailure(exception.Message);
        }

        var made = await SqliteAdapter.OpenDirectAsync(beside, cancellationToken).ConfigureAwait(false);
        if (made is not SqliteConnection after)
        {
            return CutReadFailure(made);
        }

        await using (after)
        {
            return await FillCutAsync(before, after, numbering, cut, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<CutOutcome> ReadNumberingAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var read = await SqliteAdapter.ScalarAsync(conn, null, CutNumberingSql, [], cancellationToken).ConfigureAwait(false);
        return read is SqliteScalarValue { Value: long last }
            ? new CutMade(last)
            : MapScalarFailure(read) ?? new StorageFailure("The numbering of the changes could not be read.");
    }

    private static async ValueTask<CutQuestionOutcome> QueueChangesAreGoneAsync(SqliteConnection before, long cut, CancellationToken cancellationToken)
    {
        var tidied = await AskAsync(before, QueuesTidiedSinceSql, cut, cancellationToken).ConfigureAwait(false);
        if (tidied is not false)
        {
            return tidied;
        }

        var known = await AskAsync(before, CopiedQueuesKnownSql, cut, cancellationToken).ConfigureAwait(false);
        return known is true ? await AskAsync(before, QueuesCopiedSinceSql, cut, cancellationToken).ConfigureAwait(false) : known;
    }

    private static async ValueTask<CutQuestionOutcome> AskAsync(SqliteConnection before, string question, long cut, CancellationToken cancellationToken)
    {
        var answer = await SqliteAdapter.ScalarAsync(before, null, question, [("@cut", cut)], cancellationToken).ConfigureAwait(false);
        return MapScalarFailure(answer) is { } failure ? failure : answer is SqliteScalarValue { Value: 1L };
    }

    private async ValueTask<CutOutcome> FillCutAsync(SqliteConnection before, SqliteConnection after, long numbering, long cut, CancellationToken cancellationToken)
    {
        if (await PrepareCutAsync(after, numbering, cut, cancellationToken).ConfigureAwait(false) is { } unprepared)
        {
            return unprepared;
        }

        return await CarryOverAsync(before, after, NewerChangesSql, cut, cancellationToken).ConfigureAwait(false)
            ?? await CarryOverAsync(before, after, NewerWaitingSql, cut, cancellationToken).ConfigureAwait(false)
            ?? await ReadNumberingAsync(after, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CutOutcome?> CarryOverAsync(SqliteConnection before, SqliteConnection after, string sql, long cut, CancellationToken cancellationToken)
    {
        var last = (Hlc: cut, Seq: long.MaxValue);
        while (true)
        {
            var page = await SqliteAdapter.QueryAsync(
                before,
                null,
                sql,
                [("@cut", cut), ("@hlc", last.Hlc), ("@seq", last.Seq), ("@limit", (long)CutPage), ("@invalid", DeadLetterReasons.Invalid)],
                static reader => OpLogApplier.ReadStoredEntry(reader),
                cancellationToken).ConfigureAwait(false);
            if (page is not IReadOnlyList<OpLogEntry> entries)
            {
                return page switch
                {
                    SqliteBusy busy => StorageFailure.Busy(busy.Detail),
                    SqliteStorageFailure failure => new StorageFailure(failure.Detail),
                    IReadOnlyList<OpLogEntry> => new StorageFailure("The newer changes could not be read."),
                };
            }

            if (entries.Count == 0)
            {
                return null;
            }

            if (await PlaceAllAsync(after, entries, cancellationToken).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }

            last = (entries[^1].Hlc, entries[^1].Seq);
        }
    }

    private async ValueTask<StorageFailure?> PrepareCutAsync(SqliteConnection after, long numbering, long cut, CancellationToken cancellationToken)
    {
        var settings = await SqliteAdapter.ExecuteAsync(after, null, $"{SqliteAdapter.NewDatabasePragma} PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY; PRAGMA foreign_keys = ON;", [], cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(settings) is { } unset)
        {
            return unset;
        }

        if (await PrepareSnapshotSchemaAsync(after, cancellationToken).ConfigureAwait(false) is { } schemaFailure)
        {
            return new StorageFailure(schemaFailure.Detail);
        }

        var continued = await SqliteAdapter.ExecuteAsync(after, null, ContinueNumberingSql, [("@seq", numbering)], cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(continued) ?? await RaiseEpochFloorAsync(after, cut, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CutOutcome?> PlaceAllAsync(SqliteConnection after, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        var placed = await PlaceTogetherAsync(after, entries, cancellationToken).ConfigureAwait(false);
        if (placed is StorageFailure broken)
        {
            return broken;
        }

        if (placed is true)
        {
            return null;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var outcome = await ApplyRemoteEntryAsync(after, entries[i], cancellationToken).ConfigureAwait(false);
            if (await SettlePlacedAsync(after, entries[i], outcome, cancellationToken).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }

        return null;
    }

    private readonly union CutQuestionOutcome(bool, StorageFailure);

    private async ValueTask<CutQuestionOutcome> PlaceTogetherAsync(SqliteConnection after, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count < 2 || !entries.All(static entry => IsDocumentKind(entry.Kind)))
        {
            return false;
        }

        if (!SqliteAdapter.TryBeginImmediate(after, out var tx, out var refused))
        {
            return refused;
        }

        await using (tx)
        {
            var loaded = await LoadCatalogFromDbAsync(after, tx, cancellationToken).ConfigureAwait(false);
            if (loaded is not CompiledSchemaCatalog catalog)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return loaded is StorageFailure unread ? unread : false;
            }

            var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
            for (var i = 0; i < entries.Count; i++)
            {
                var staged = await OpLogApplier.StageNewAsync(after, tx, catalog, OpLogApplier.WithPayloadEpoch(entries[i]), histories: null, now, nodeId, cancellationToken).ConfigureAwait(false);
                if (staged is not RemoteOpApplied)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return false;
                }
            }

            return await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false) is int;
        }
    }

    private async ValueTask<CutOutcome?> SettlePlacedAsync(SqliteConnection after, OpLogEntry entry, ApplyRemoteOpOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome is not RemoteOpDeferred deferred)
        {
            return outcome switch
            {
                RemoteOpInvalid invalid => new CutNotSafe("change_refused", $"A newer change cannot be carried over: {invalid.Reason}"),
                StorageFailure failure => failure,
                RemoteOpApplied or RemoteOpDuplicate or RemoteOpSuperseded or RemoteOpDeferred => null,
            };
        }

        var resolved = await ResolveWaitKeyAsync(after, new SchemaCache(), entry, deferred, cancellationToken).ConfigureAwait(false);
        if (resolved is StorageFailure unresolved)
        {
            return unresolved;
        }

        var key = ResolveParkedWaitKey(resolved is string found ? found : string.Empty, entry, deferred);
        return await ParkDeferredAsync(after, null, entry with { Seq = 0 }, null, deferred.Reason, key, cancellationToken).ConfigureAwait(false) switch
        {
            int rows when rows > 0 => null,
            int => new CutNotSafe("too_many_waiting", string.Create(CultureInfo.InvariantCulture, $"More than {MaxParkedOps} newer changes wait for something else.")),
            SqliteUniqueViolation unique => new StorageFailure(unique.Detail),
            SqliteForeignKeyViolation reference => new StorageFailure(reference.Detail),
            SqliteConstraintViolation constraint => new StorageFailure(constraint.Detail),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    private static async ValueTask<CutStepOutcome?> CompareCutAsync(string path, string beside, long cut, CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(beside, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection after)
        {
            return CutReadFailure(opened);
        }

        await using (after)
        {
            var attached = await SqliteAdapter.ExecuteAsync(after, null, "ATTACH DATABASE @before AS before_cut;", [("@before", path)], cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(attached) is { } unattached)
            {
                return unattached;
            }

            return await FirstDifferenceAsync(after, LostByCutSql, cut, "A newer document of this collection would be lost", cancellationToken).ConfigureAwait(false)
                ?? await FirstDifferenceAsync(after, RevivedByCutSql, cut, "A replaced or deleted document of this collection would come back", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<CutStepOutcome?> FirstDifferenceAsync(SqliteConnection after, string sql, long cut, string meaning, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(after, null, sql, [("@cut", cut)], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> { Count: 0 } => null,
            IReadOnlyList<string> found => new CutNotSafe("documents_differ", $"{meaning}: {found[0]}."),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    private const string OwnChangesSql = """
        SELECT MAX(
            COALESCE((SELECT MAX(seq) FROM _ts_oplog), 0),
            (SELECT COUNT(*) FROM (SELECT 1 FROM _ts_deferred_ops WHERE source_peer = '' LIMIT 1)));
        """;

    private static async ValueTask<PeerCursorOutcome> RunReadLocalLastSeqAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await SqliteAdapter.ScalarAsync(conn, null, OwnChangesSql, [], cancellationToken).ConfigureAwait(false) switch
            {
                SqliteScalarValue { Value: long lastSeq } => lastSeq,
                SqliteScalarValue => new StorageFailure("The number of the last change is not an integer."),
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }
}

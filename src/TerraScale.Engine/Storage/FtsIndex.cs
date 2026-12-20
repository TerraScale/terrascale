using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static class FtsIndex
{
    private const int ReindexBatchSize = 500;

    public static async ValueTask<SqliteQueryOutcome<long>> LookupRowidAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string collection,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collection));
        return await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT rowid FROM {table} WHERE id = @id LIMIT 1;",
            [("@id", id)],
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
    }

    public static ValueTask<SqliteWriteOutcome> SyncRowidAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        long rowid,
        string id,
        string searchText,
        bool freshInsert,
        string? previousSearchText,
        CancellationToken cancellationToken)
    {
        if (!compiled.HasSearchableFields)
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(0);
        }

        if (freshInsert)
        {
            if (searchText.Length == 0)
            {
                return ValueTask.FromResult<SqliteWriteOutcome>(0);
            }

            return SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                compiled.FtsUpsertSql,
                [("@rowid", rowid), ("@id", id), ("@content", searchText)],
                cancellationToken);
        }

        if (previousSearchText is not null && string.Equals(previousSearchText, searchText, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(0);
        }

        if (searchText.Length == 0)
        {
            return SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                compiled.FtsDeleteRowidSql,
                [("@rowid", rowid)],
                cancellationToken);
        }

        return SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            compiled.FtsUpsertSql,
            [("@rowid", rowid), ("@id", id), ("@content", searchText)],
            cancellationToken);
    }

    public static ValueTask<SqliteWriteOutcome> DeleteRowidAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        long rowid,
        CancellationToken cancellationToken)
    {
        if (!compiled.HasSearchableFields)
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(0);
        }

        return SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            compiled.FtsDeleteRowidSql,
            [("@rowid", rowid)],
            cancellationToken);
    }

    public static async ValueTask<SqliteWriteOutcome> SyncAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string id,
        string searchText,
        bool freshInsert,
        CancellationToken cancellationToken)
    {
        if (freshInsert && searchText.Length == 0)
        {
            return 0;
        }

        var rowid = await LookupRowidAsync(conn, tx, collection, id, cancellationToken).ConfigureAwait(false);
        return rowid switch
        {
            IReadOnlyList<long> found when found.Count > 0 => await WriteRowAsync(conn, tx, collection, found[0], id, searchText, freshInsert, cancellationToken).ConfigureAwait(false),
            IReadOnlyList<long> => 0,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static async ValueTask<SqliteWriteOutcome> RemoveAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string id,
        CancellationToken cancellationToken)
    {
        var rowid = await LookupRowidAsync(conn, tx, collection, id, cancellationToken).ConfigureAwait(false);
        return rowid switch
        {
            IReadOnlyList<long> found when found.Count > 0 => await DeleteRowidAsync(conn, tx, collection, found[0], cancellationToken).ConfigureAwait(false),
            IReadOnlyList<long> => 0,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static ValueTask<SqliteWriteOutcome> DeleteRowidAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        long rowid,
        CancellationToken cancellationToken)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        return SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {fts} WHERE rowid = @rowid;", [("@rowid", rowid)], cancellationToken);
    }

    internal sealed class PendingRefresh
    {
        private Dictionary<CollectionDefinition, HashSet<long>>? _rows;

        public async ValueTask<SqliteWriteOutcome?> CollectBulkAsync(
            SqliteConnection conn,
            SqliteTransaction tx,
            CompiledCollection compiled,
            IEnumerable<string> ids,
            CancellationToken cancellationToken)
        {
            var parents = JsonSerializer.Serialize(ids, EngineJson.Options);
            foreach (var edge in compiled.DeleteChildren)
            {
                var failure = await CollectAsync(conn, tx, edge, parents, cancellationToken, bulk: true).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
            return null;
        }

        public async ValueTask<SqliteWriteOutcome?> CollectAsync(
            SqliteConnection conn,
            SqliteTransaction tx,
            DeleteChildEdge edge,
            string id,
            CancellationToken cancellationToken,
            bool bulk = false)
        {
            var sql = bulk ? edge.BulkSql : edge.ChildrenSql;
            if (!edge.Searchable)
            {
                var updated = await SqliteAdapter.ExecuteAsync(conn, tx, sql, [("@parent", id)], cancellationToken).ConfigureAwait(false);
                return updated is int ? null : updated;
            }

            var rows = await SqliteAdapter.QueryAsync(
                conn, tx, sql, [("@parent", id)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<long> found => Add(edge.Child, found),
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
            };
        }

        private SqliteWriteOutcome? Add(CollectionDefinition child, IReadOnlyList<long> found)
        {
            if (found.Count == 0) { return null; }
            _rows ??= [];
            if (!_rows.TryGetValue(child, out var ids)) { ids = []; _rows.Add(child, ids); }
            ids.UnionWith(found);
            return null;
        }

        public async ValueTask<SqliteWriteOutcome> ApplyAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
        {
            if (_rows is null) { return 0; }
            foreach (var (schema, ids) in _rows)
            {
                foreach (var batch in ids.Chunk(ReindexBatchSize))
                {
                    var written = await ReindexRowsAsync(conn, tx, schema, cancellationToken, rowids: batch).ConfigureAwait(false);
                    if (written is not int) { return written; }
                }
            }

            return 0;
        }
    }

    internal static async ValueTask<SqliteWriteOutcome> RepairSetNullAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IEnumerable<CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        foreach (var schema in schemas)
        {
            if (!Identifiers.IsValidName(schema.Name) || schema.Fields is null ||
                schema.Fields.Any(static field => field is null || !Identifiers.IsValidName(field.Name)))
            {
                return new SqliteStorageFailure("Invalid collection metadata during search index repair.");
            }
            if (!schema.Fields.Any(DeleteChildEdge.RefreshesSearch)) { continue; }
            var repaired = await ReindexRowsAsync(conn, tx, schema, cancellationToken, repairSetNull: true).ConfigureAwait(false);
            if (repaired is not int) { return repaired; }
        }
        return 0;
    }

    public static ValueTask<SqliteWriteOutcome> ReindexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken) =>
        ReindexRowsAsync(conn, tx, schema, cancellationToken);

    private readonly record struct ReindexRow(long Rowid, string Id, string? Content);

    private static async ValueTask<SqliteWriteOutcome> ReindexRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken,
        long[]? rowids = null,
        bool repairSetNull = false)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var rowidOrdinal = DocumentCodec.SelectColumnCount(schema);
        var filter = rowids is null ? "t0.rowid > @after" : "t0.rowid IN (SELECT value FROM json_each(@rowids))";
        var source = $"{selectCols}, t0.rowid FROM {table} t0";
        if (repairSetNull)
        {
            var nullable = schema.Fields.Where(DeleteChildEdge.RefreshesSearch)
                .Select(static field => $"t0.{Identifiers.Quote(Identifiers.FieldColumn(field.Name))} IS NULL");
            filter += $" AND ({string.Join(" OR ", nullable)})";
            var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
            source = $"{selectCols}, t0.rowid, f.content FROM {table} t0 LEFT JOIN {fts} f ON f.rowid = t0.rowid AND f.doc_id = t0.id";
        }

        var sql = $"SELECT {source} WHERE {filter} ORDER BY t0.rowid ASC LIMIT @limit;";
        long after = long.MinValue;
        var touched = 0;
        while (true)
        {
            var batch = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                sql,
                rowids is null
                    ? [("@after", after), ("@limit", ReindexBatchSize)]
                    : [("@rowids", JsonSerializer.Serialize(rowids, EngineJson.Options)), ("@limit", ReindexBatchSize)],
                reader =>
                {
                    var doc = DocumentCodec.ReadRow(schema, reader);
                    var text = DocumentCodec.ComputeSearchText(schema, doc.Data);
                    var unchanged = repairSetNull && (reader.IsDBNull(rowidOrdinal + 1)
                        ? text.Length == 0
                        : text == reader.GetString(rowidOrdinal + 1));
                    return new ReindexRow(reader.GetInt64(rowidOrdinal), doc.Id, unchanged ? null : text);
                },
                cancellationToken).ConfigureAwait(false);
            var rows = batch switch
            {
                IReadOnlyList<ReindexRow> found => found,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (rows is null)
            {
                return batch switch
                {
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                    IReadOnlyList<ReindexRow> => 0,
                };
            }

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                after = row.Rowid;
                if (row.Content is null) { continue; }
                var written = await WriteRowAsync(
                    conn,
                    tx,
                    schema.Name,
                    row.Rowid,
                    row.Id,
                    row.Content,
                    freshInsert: false,
                    cancellationToken).ConfigureAwait(false);
                if (written is not int)
                {
                    return written;
                }

                touched++;
            }

            if (rowids is not null || rows.Count < ReindexBatchSize)
            {
                return touched;
            }
        }
    }

    public static async ValueTask<SqliteWriteOutcome> WriteRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        long rowid,
        string id,
        string searchText,
        bool freshInsert,
        CancellationToken cancellationToken)
    {
        if (searchText.Length == 0)
        {
            return freshInsert ? 0 : await DeleteRowidAsync(conn, tx, collection, rowid, cancellationToken).ConfigureAwait(false);
        }

        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"INSERT OR REPLACE INTO {fts} (rowid, doc_id, content) VALUES (@rowid, @id, @content);",
            [("@rowid", rowid), ("@id", id), ("@content", searchText)],
            cancellationToken).ConfigureAwait(false);
    }
}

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

    public static bool HasSearchableFields(CollectionDefinition schema)
    {
        if (schema.Mode != CollectionMode.Schema)
        {
            return true;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable)
            {
                return true;
            }
        }

        return false;
    }

    public static ValueTask<SqliteScalarOutcome> ProbeExistsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string collection,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ScalarAsync(
            conn,
            tx,
            "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = @name LIMIT 1;",
            [("@name", Identifiers.FtsTable(collection))],
            cancellationToken);

    public static async ValueTask<SqliteWriteOutcome> DeleteRowidAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        long rowid,
        CancellationToken cancellationToken)
    {
        var exists = await ProbeExistsAsync(conn, tx, collection, cancellationToken).ConfigureAwait(false);
        switch (exists)
        {
            case SqliteScalarValue { Value: null or DBNull }:
                return 0;
            case SqliteScalarValue:
                break;
            case SqliteUniqueViolation u:
                return u;
            case SqliteForeignKeyViolation fk:
                return fk;
            case SqliteConstraintViolation c:
                return c;
            case SqliteBusy b:
                return b;
            case SqliteStorageFailure f:
                return f;
        }

        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        return await SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {fts} WHERE rowid = @rowid;", [("@rowid", rowid)], cancellationToken).ConfigureAwait(false);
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

        public void Track(CollectionDefinition child, IReadOnlyList<long> found) => Add(child, found);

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

    internal static async ValueTask<SqliteWriteOutcome> RepairAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IEnumerable<CollectionDefinition> schemas,
        bool rebuildAll,
        CancellationToken cancellationToken)
    {
        foreach (var schema in schemas)
        {
            if (!Identifiers.IsValidName(schema.Name) || schema.Fields is null ||
                schema.Fields.Any(static field => field is null || !Identifiers.IsValidName(field.Name)))
            {
                return new SqliteStorageFailure("Invalid collection metadata during search index repair.");
            }
            if (rebuildAll)
            {
                var rebuilt = await ReindexAsync(conn, tx, schema, cancellationToken).ConfigureAwait(false);
                if (rebuilt is not int) { return rebuilt; }
                continue;
            }
            if (!schema.Fields.Any(DeleteChildEdge.RefreshesSearch) || !HasSearchableFields(schema)) { continue; }
            var exists = await ProbeExistsAsync(conn, tx, schema.Name, cancellationToken).ConfigureAwait(false);
            switch (exists)
            {
                case SqliteScalarValue { Value: null or DBNull }:
                    continue;
                case SqliteScalarValue:
                    break;
                case SqliteUniqueViolation u:
                    return u;
                case SqliteForeignKeyViolation fk:
                    return fk;
                case SqliteConstraintViolation c:
                    return c;
                case SqliteBusy b:
                    return b;
                case SqliteStorageFailure f:
                    return f;
            }
            var repaired = await ReindexRowsAsync(conn, tx, schema, cancellationToken, repairSetNull: true).ConfigureAwait(false);
            if (repaired is not int) { return repaired; }
        }
        return 0;
    }

    public static async ValueTask<SqliteWriteOutcome> ReindexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        if (!HasSearchableFields(schema))
        {
            return await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropFtsSql(schema.Name), [], cancellationToken).ConfigureAwait(false);
        }
        var recreate = $"{SchemaCompiler.BuildDropFtsSql(schema.Name)} {SchemaCompiler.BuildCreateFtsSql(schema.Name)}";
        var reset = await SqliteAdapter.ExecuteAsync(conn, tx, recreate, [], cancellationToken).ConfigureAwait(false);
        if (reset is not int) { return reset; }
        return await ReindexRowsAsync(conn, tx, schema, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct ReindexRow(long Rowid, string Id, string Content);

    private static async ValueTask<SqliteWriteOutcome> ReindexRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken,
        long[]? rowids = null,
        bool repairSetNull = false)
    {
        if (!HasSearchableFields(schema))
        {
            if (rowids is not null || repairSetNull)
            {
                return 0;
            }

            return await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropFtsSql(schema.Name), [], cancellationToken).ConfigureAwait(false);
        }

        if (rowids is null && !repairSetNull)
        {
            var ensured = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(schema.Name), [], cancellationToken).ConfigureAwait(false);
            if (ensured is not int)
            {
                return ensured;
            }
        }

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
                    return new ReindexRow(reader.GetInt64(rowidOrdinal), doc.Id, text);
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
                var written = await WriteRowAsync(
                    conn,
                    tx,
                    schema.Name,
                    row.Rowid,
                    row.Id,
                    row.Content,
                    freshInsert: rowids is null && !repairSetNull,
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
        if (!freshInsert)
        {
            var deleted = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                $"DELETE FROM {fts} WHERE rowid = @rowid;",
                [("@rowid", rowid)],
                cancellationToken).ConfigureAwait(false);
            if (deleted is not int)
            {
                return deleted;
            }
        }

        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"INSERT INTO {fts} (rowid, doc_id, content) VALUES (@rowid, @id, @content);",
            [("@rowid", rowid), ("@id", id), ("@content", searchText)],
            cancellationToken).ConfigureAwait(false);
    }
}

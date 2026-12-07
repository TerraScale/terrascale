using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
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

    public static async ValueTask<SqliteWriteOutcome> ReindexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var rowidOrdinal = DocumentCodec.SelectColumnCount(schema);
        long after = long.MinValue;
        var touched = 0;
        while (true)
        {
            var batch = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                $"SELECT {selectCols}, t0.rowid FROM {table} t0 WHERE t0.rowid > @after ORDER BY t0.rowid ASC LIMIT @limit;",
                [("@after", after), ("@limit", ReindexBatchSize)],
                reader => (Doc: DocumentCodec.ReadRow(schema, reader), Rowid: reader.GetInt64(rowidOrdinal)),
                cancellationToken).ConfigureAwait(false);
            var rows = batch switch
            {
                IReadOnlyList<(StoredDocument Doc, long Rowid)> found => found,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (rows is null)
            {
                return batch switch
                {
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                    IReadOnlyList<(StoredDocument Doc, long Rowid)> => 0,
                };
            }

            for (var i = 0; i < rows.Count; i++)
            {
                var written = await WriteRowAsync(
                    conn,
                    tx,
                    schema.Name,
                    rows[i].Rowid,
                    rows[i].Doc.Id,
                    DocumentCodec.ComputeSearchText(schema, rows[i].Doc.Data),
                    freshInsert: false,
                    cancellationToken).ConfigureAwait(false);
                if (written is not int)
                {
                    return written;
                }

                after = rows[i].Rowid;
                touched++;
            }

            if (rows.Count < ReindexBatchSize)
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

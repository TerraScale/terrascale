using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly union FtsModeOutcome(FtsTableMode, SqliteBusy, SqliteStorageFailure);

internal static class FtsIndex
{
    private const int ReindexBatchSize = 500;

    public static async ValueTask<FtsModeOutcome> DetectModeAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var ftsName = Identifiers.FtsTable(collection);
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = @name LIMIT 1;",
            [("@name", ftsName)],
            static reader => reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> found when found.Count > 0 => CompiledCollectionStorage.ParseFtsTableMode(found[0]),
            IReadOnlyList<string> => FtsTableMode.None,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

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

        var mode = await DetectModeAsync(conn, tx, collection, cancellationToken).ConfigureAwait(false);
        return mode switch
        {
            FtsTableMode.None => 0,
            FtsTableMode m => await SyncAsync(conn, tx, collection, id, searchText, freshInsert, isContentless: m == FtsTableMode.CompactContentless, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static async ValueTask<SqliteWriteOutcome> SyncAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string id,
        string searchText,
        bool freshInsert,
        bool isContentless,
        CancellationToken cancellationToken)
    {
        if (freshInsert && searchText.Length == 0)
        {
            return 0;
        }

        var rowid = await LookupRowidAsync(conn, tx, collection, id, cancellationToken).ConfigureAwait(false);
        return rowid switch
        {
            IReadOnlyList<long> found when found.Count > 0 => await WriteRowAsync(conn, tx, collection, found[0], id, searchText, freshInsert, isContentless, cancellationToken).ConfigureAwait(false),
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
        var mode = await DetectModeAsync(conn, tx, collection, cancellationToken).ConfigureAwait(false);
        return mode switch
        {
            FtsTableMode.None => 0,
            FtsTableMode => await RemoveExistingAsync(conn, tx, collection, id, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SqliteWriteOutcome> RemoveExistingAsync(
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

    public static string BuildMergeSql(string collection, int pages = -16)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        return $"INSERT INTO {fts}({fts}, rank) VALUES('merge', {pages.ToString(CultureInfo.InvariantCulture)});";
    }

    public static async ValueTask<SqliteWriteOutcome> MergeAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string collection,
        int pages = -16,
        CancellationToken cancellationToken = default)
    {
        var mode = await DetectModeAsync(conn, tx, collection, cancellationToken).ConfigureAwait(false);
        return mode switch
        {
            FtsTableMode.None => 0,
            FtsTableMode => await SqliteAdapter.ExecuteAsync(
                conn, tx, BuildMergeSql(collection, pages), [], cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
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

    public static ValueTask<SqliteWriteOutcome> ReindexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken,
        bool freshTable = false) =>
        ReindexCoreAsync(conn, tx, schema, indexExtraOverride: null, freshTable: freshTable, cancellationToken: cancellationToken);

    public static ValueTask<SqliteWriteOutcome> ReindexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        CancellationToken cancellationToken,
        bool freshTable = false) =>
        ReindexCoreAsync(conn, tx, compiled.Schema, indexExtraOverride: compiled.IndexExtraForSearch, freshTable: freshTable, cancellationToken: cancellationToken);

    private static bool ShouldSkipReindex(CollectionDefinition schema) =>
        (schema.Mode == CollectionMode.Schema && !schema.Fields.Any(static field => field.Searchable))
        || (schema.Mode == CollectionMode.Schemaless && schema.SearchUndeclared == false)
        || (schema.Mode == CollectionMode.Hybrid && schema.SearchUndeclared == false && !schema.Fields.Any(static field => field.Searchable));

    private static async ValueTask<SqliteWriteOutcome> ReindexCoreAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        bool? indexExtraOverride,
        bool freshTable,
        CancellationToken cancellationToken)
    {
        if (!freshTable)
        {
            var modeOutcome = await DetectModeAsync(conn, tx, schema.Name, cancellationToken).ConfigureAwait(false);
            FtsTableMode? detected = modeOutcome switch
            {
                FtsTableMode m => m,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (detected is not { } mode)
            {
                return modeOutcome switch
                {
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                    FtsTableMode => 0,
                };
            }

            if (mode == FtsTableMode.None)
            {
                return 0;
            }

            var isContentless = mode == FtsTableMode.CompactContentless;
            var recreate = $"{SchemaCompiler.BuildDropFtsSql(schema.Name)} {SchemaCompiler.BuildCreateFtsSql(schema.Name, compact: isContentless)}";
            var reset = await SqliteAdapter.ExecuteAsync(conn, tx, recreate, [], cancellationToken).ConfigureAwait(false);
            if (reset is not int)
            {
                return reset;
            }
        }

        if (ShouldSkipReindex(schema))
        {
            return 0;
        }

        return await ReindexRowsAsync(conn, tx, schema, cancellationToken, freshTable: true, indexExtraOverride: indexExtraOverride).ConfigureAwait(false);
    }

    private readonly record struct ReindexRow(long Rowid, string Id, string? Content, SqliteStorageFailure? Failure = null);

    private static async ValueTask<SqliteWriteOutcome> ReindexRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken,
        long[]? rowids = null,
        bool repairSetNull = false,
        bool freshTable = false,
        bool? indexExtraOverride = null)
    {
        if (!HasSearchableFields(schema)) { return 0; }
        var modeOutcome = await DetectModeAsync(conn, tx, schema.Name, cancellationToken).ConfigureAwait(false);
        FtsTableMode? detected = modeOutcome switch
        {
            FtsTableMode m => m,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (detected is not { } mode)
        {
            return modeOutcome switch
            {
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
                FtsTableMode => 0,
            };
        }

        if (mode == FtsTableMode.None)
        {
            return 0;
        }

        _ = await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);

        var isContentless = mode == FtsTableMode.CompactContentless;
        var fullRebuild = rowids is null && !repairSetNull;
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
        if (fullRebuild && !freshTable)
        {
            var clearSql = isContentless
                ? $"INSERT INTO {fts}({fts}) VALUES('delete-all');"
                : $"DELETE FROM {fts};";
            var cleared = await SqliteAdapter.ExecuteAsync(conn, tx, clearSql, [], cancellationToken).ConfigureAwait(false);
            if (cleared is not int)
            {
                return cleared;
            }
        }

        var indexExtraForSearch = indexExtraOverride ?? ComputeIndexExtraForSearch(schema, mode);
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var rowidOrdinal = DocumentCodec.SelectColumnCount(schema);
        var filter = rowids is null ? "t0.rowid > @after" : "t0.rowid IN (SELECT value FROM json_each(@rowids))";
        var source = $"{selectCols}, t0.rowid FROM {table} t0";
        var joinLegacyContent = repairSetNull && !isContentless;
        if (repairSetNull)
        {
            var nullable = schema.Fields.Where(DeleteChildEdge.RefreshesSearch)
                .Select(static field => $"t0.{Identifiers.Quote(Identifiers.FieldColumn(field.Name))} IS NULL");
            filter += $" AND ({string.Join(" OR ", nullable)})";
            if (joinLegacyContent)
            {
                source = $"{selectCols}, t0.rowid, f.content FROM {table} t0 LEFT JOIN {fts} f ON f.rowid = t0.rowid AND f.doc_id = t0.id";
            }
        }

        var sql = $"SELECT {source} WHERE {filter} ORDER BY t0.rowid ASC LIMIT @limit;";
        long after = long.MinValue;
        var touched = 0;
        var freshInsert = fullRebuild;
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
                    var id = reader.GetString(0);
                    if (ComputeSearchTextFromReader(schema, reader, indexExtraForSearch, out var text) is { } decodeFailure)
                    {
                        return new ReindexRow(0, string.Empty, null, decodeFailure);
                    }

                    var unchanged = joinLegacyContent && (reader.IsDBNull(rowidOrdinal + 1)
                        ? text.Length == 0
                        : text == reader.GetString(rowidOrdinal + 1));
                    return new ReindexRow(reader.GetInt64(rowidOrdinal), id, unchanged ? null : text);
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
                if (row.Failure is { } decodeFailure)
                {
                    return decodeFailure;
                }

                after = row.Rowid;
                if (row.Content is null)
                {
                    continue;
                }

                var written = await WriteRowAsync(
                    conn,
                    tx,
                    schema.Name,
                    row.Rowid,
                    row.Id,
                    row.Content,
                    freshInsert: freshInsert,
                    isContentless: isContentless,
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

    private static bool ComputeIndexExtraForSearch(CollectionDefinition schema, FtsTableMode mode)
    {
        if (schema.Mode == CollectionMode.Schema || schema.SearchUndeclared == false)
        {
            return false;
        }

        if (schema.SearchUndeclared == true || schema.Mode == CollectionMode.Schemaless || mode == FtsTableMode.Legacy)
        {
            return true;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable)
            {
                return false;
            }
        }

        return true;
    }

    private static SqliteStorageFailure? ComputeSearchTextFromReader(
        CollectionDefinition schema,
        SqliteDataReader reader,
        bool indexExtraForSearch,
        out string searchText)
    {
        var sb = new StringBuilder();
        if (schema.Mode == CollectionMode.Schemaless)
        {
            if (!indexExtraForSearch || schema.SearchUndeclared == false)
            {
                searchText = string.Empty;
                return null;
            }

            if (!reader.IsDBNull(3)
                && AppendJsonBytesForSearch(sb, reader.GetFieldValue<byte[]>(3), includeScalars: false, schema.Name, "_data") is { } dataError)
            {
                searchText = string.Empty;
                return dataError;
            }

            searchText = sb.ToString();
            return null;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (!field.Searchable)
            {
                continue;
            }

            var ordinal = 3 + i;
            if (reader.IsDBNull(ordinal))
            {
                continue;
            }

            switch (field.Type)
            {
                case FieldType.Text:
                case FieldType.DateTime:
                case FieldType.Ref:
                    DocumentCodec.AppendToken(sb, reader.GetString(ordinal));
                    break;
                case FieldType.Whole:
                    DocumentCodec.AppendToken(sb, reader.GetInt64(ordinal).ToString(CultureInfo.InvariantCulture));
                    break;
                case FieldType.Real:
                    DocumentCodec.AppendToken(sb, EngineJson.ToElement(reader.GetDouble(ordinal)).GetRawText());
                    break;
                case FieldType.Bool:
                    DocumentCodec.AppendToken(sb, reader.GetInt64(ordinal) != 0 ? "true" : "false");
                    break;
                case FieldType.Json:
                    if (AppendJsonBytesForSearch(sb, reader.GetFieldValue<byte[]>(ordinal), includeScalars: true, schema.Name, field.Name) is { } jsonError)
                    {
                        searchText = string.Empty;
                        return jsonError;
                    }
                    break;
            }
        }

        if (schema.Mode == CollectionMode.Hybrid && indexExtraForSearch && schema.SearchUndeclared != false)
        {
            var extraOrdinal = 3 + schema.Fields.Count;
            if (!reader.IsDBNull(extraOrdinal)
                && AppendJsonBytesForSearch(sb, reader.GetFieldValue<byte[]>(extraOrdinal), includeScalars: false, schema.Name, "_extra") is { } extraError)
            {
                searchText = string.Empty;
                return extraError;
            }
        }

        searchText = sb.ToString();
        return null;
    }

    private static SqliteStorageFailure? AppendJsonBytesForSearch(
        StringBuilder sb,
        byte[] rawBytes,
        bool includeScalars,
        string collectionName,
        string fieldName)
    {
        if (rawBytes.Length == 0 || (rawBytes.Length == 2 && rawBytes[0] == (byte)'{' && rawBytes[1] == (byte)'}'))
        {
            return null;
        }

        byte[] decoded;
        if (PayloadCodec.IsEncodedBlob(rawBytes))
        {
            if (!PayloadCodec.TryDecodeToUtf8(rawBytes, out decoded))
            {
                return new SqliteStorageFailure($"Failed to decode compact payload for '{collectionName}.{fieldName}' during search reindex.");
            }
        }
        else
        {
            decoded = rawBytes;
        }

        if (decoded.Length == 0 || (decoded.Length == 2 && decoded[0] == (byte)'{' && decoded[1] == (byte)'}'))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(decoded);
            DocumentCodec.AppendSearchValue(sb, doc.RootElement, includeScalars);
        }
        catch (JsonException)
        {
            DocumentCodec.AppendToken(sb, Encoding.UTF8.GetString(decoded));
        }

        return null;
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
        var mode = await DetectModeAsync(conn, tx, collection, cancellationToken).ConfigureAwait(false);
        return mode switch
        {
            FtsTableMode.None => 0,
            FtsTableMode m => await WriteRowAsync(conn, tx, collection, rowid, id, searchText, freshInsert, isContentless: m == FtsTableMode.CompactContentless, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static async ValueTask<SqliteWriteOutcome> WriteRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        long rowid,
        string id,
        string searchText,
        bool freshInsert,
        bool isContentless,
        CancellationToken cancellationToken)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        if (isContentless)
        {
            if (!freshInsert)
            {
                var deleted = await DeleteRowidAsync(conn, tx, collection, rowid, cancellationToken).ConfigureAwait(false);
                if (deleted is not int)
                {
                    return deleted;
                }
            }

            if (searchText.Length == 0)
            {
                return 0;
            }

            return await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                $"INSERT INTO {fts} (rowid, content) VALUES (@rowid, @content);",
                [("@rowid", rowid), ("@content", searchText)],
                cancellationToken).ConfigureAwait(false);
        }

        if (searchText.Length == 0)
        {
            return freshInsert ? 0 : await DeleteRowidAsync(conn, tx, collection, rowid, cancellationToken).ConfigureAwait(false);
        }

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

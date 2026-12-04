using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private SemaphoreSlim GetGate(string databaseKey) =>
        _gates.GetOrAdd(databaseKey, static _ => new SemaphoreSlim(1, 1));

    private string DatabasePath(string databaseKey)
    {
        Directory.CreateDirectory(_dbsDirectory);
        var safe = databaseKey.Replace('/', '_').Replace('\\', '_');
        return Path.Combine(_dbsDirectory, $"{safe}.db");
    }

    private const string DatabaseBootstrapSql = $"{SqliteAdapter.WalPragma}\n{SchemaCompiler.BootstrapSql}";

    private async ValueTask<SqliteOpenOutcome> OpenAndBootstrapAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_bootstrapped.ContainsKey(databaseKey))
        {
            return await SqliteAdapter.OpenAsync(DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
        }

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<SqliteOpenOutcome> OpenAndBootstrapLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var openOutcome = await SqliteAdapter.OpenAsync(DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn when _bootstrapped.ContainsKey(databaseKey) => conn,
            SqliteConnection conn => await BootstrapConnectionAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private async ValueTask<SqliteOpenOutcome> BootstrapConnectionAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, DatabaseBootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await BootstrapReplicationAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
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

    internal static async ValueTask<LoadSchemasOutcome> LoadSchemasAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var query = await SqliteAdapter.QueryAsync(
            conn,
            transaction,
            "SELECT name, definition FROM _ts_collections ORDER BY name ASC;",
            [],
            static reader => (Name: reader.GetString(0), Json: reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<(string Name, string Json)> rows => ParseSchemaRows(rows),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static LoadSchemasOutcome ParseSchemaRows(IReadOnlyList<(string Name, string Json)> rows)
    {
        var map = new Dictionary<string, CollectionDefinition>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var parsed = EngineJson.ParseSchema(rows[i].Json);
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
        return map;
    }

    private static StorageFailure? AddSchema(Dictionary<string, CollectionDefinition> map, CollectionDefinition def)
    {
        map[def.Name] = def;
        return null;
    }

    private readonly union FetchSingleOutcome(StoredDocument, DocumentNotFound, StorageFailure);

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
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

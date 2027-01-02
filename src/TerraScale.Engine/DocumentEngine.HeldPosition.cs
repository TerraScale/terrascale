using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct HeldPosition(DatabaseSummaryOutcome Summary, bool Opened);

public sealed partial class DocumentEngine
{
    private const string CustomerOpeningChangesNothingSql = """
        SELECT (SELECT user_version FROM pragma_user_version) = @version
            AND (SELECT COUNT(DISTINCT name) FROM sqlite_schema WHERE name IN (SELECT value FROM json_each(@objects))) = json_array_length(@objects)
            AND EXISTS (SELECT 1 FROM _ts_catalog_version WHERE id = 1)
            AND EXISTS (SELECT 1 FROM _ts_meta WHERE key = @repaired AND value = '1')
            AND NOT EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE attempts >= 0);
        """;

    private const string PlatformOpeningChangesNothingSql = """
        SELECT (SELECT user_version FROM pragma_user_version) = @version
            AND (SELECT COUNT(DISTINCT name) FROM sqlite_schema WHERE name IN (SELECT value FROM json_each(@objects))) = json_array_length(@objects)
            AND EXISTS (SELECT 1 FROM _ts_catalog_version WHERE id = 1)
            AND EXISTS (SELECT 1 FROM _ts_meta WHERE key = @repaired AND value = '1')
            AND NOT EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE attempts >= 0)
            AND NOT EXISTS (SELECT 1 FROM _ts_db_tombstones WHERE origin_node <> @self AND hlc > queued_hlc)
            AND NOT EXISTS (SELECT 1 FROM _ts_pending_db_deletes WHERE seeded <= 0)
            AND NOT EXISTS (SELECT 1 FROM _ts_replication_backlogs NOT INDEXED);
        """;

    private static readonly Lazy<string> CustomerBootstrapObjects = new(() => ListBootstrapObjects(isPlatform: false));

    private static readonly Lazy<string> PlatformBootstrapObjects = new(() => ListBootstrapObjects(isPlatform: true));

    public async ValueTask<HeldPosition> ReadHeldPositionAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (Identifiers.IsValidDatabaseKey(databaseKey)
            && await ReadClosedPositionAsync(databaseKey, cancellationToken).ConfigureAwait(false) is { } closed)
        {
            Clock.SeedFrom(closed.MaxHlc);
            return new HeldPosition(closed, Opened: false);
        }

        return new HeldPosition(await GetHeldReplicationSummaryAsync(databaseKey, cancellationToken).ConfigureAwait(false), Opened: true);
    }

    public async ValueTask<PeerCursorOutcome> ReadHeldRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken = default) =>
        Identifiers.IsValidDatabaseKey(databaseKey)
        && await ReadClosedPositionAsync(databaseKey, cancellationToken).ConfigureAwait(false) is { } closed
            ? closed.RestoreEpoch
            : await GetRestoreEpochAsync(databaseKey, cancellationToken).ConfigureAwait(false);

    private async ValueTask<DatabaseReplicationSummary?> ReadClosedPositionAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (_hot.IsHot(databaseKey) || !DatabaseExists(databaseKey))
        {
            return null;
        }

        var opened = await SqliteAdapter.OpenDirectAsync(DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadUnchangedPositionAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
    }

    private async ValueTask<DatabaseReplicationSummary?> ReadUnchangedPositionAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            if (conn.Handle is not { } handle)
            {
                return null;
            }

            SqliteAdapter.SkipCheckpointOnClose(handle);
            if (!await OpeningChangesNothingAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var summary = await RunGetHeldSummaryAsync(conn, databaseKey, withOrigins: true, cancellationToken).ConfigureAwait(false);
            return summary switch
            {
                DatabaseReplicationSummary found => found,
                StorageFailure => null,
            };
        }
    }

    private async ValueTask<bool> OpeningChangesNothingAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        var journal = await SqliteAdapter.ScalarAsync(conn, transaction: null, "PRAGMA journal_mode;", [], cancellationToken).ConfigureAwait(false);
        if (journal is not SqliteScalarValue { Value: "wal" })
        {
            return false;
        }

        var isPlatform = IsPlatformDatabaseKey(databaseKey);
        var unchanged = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            isPlatform ? PlatformOpeningChangesNothingSql : CustomerOpeningChangesNothingSql,
            [("@version", CurrentSchemaVersion), ("@objects", isPlatform ? PlatformBootstrapObjects.Value : CustomerBootstrapObjects.Value), ("@repaired", SetNullRepairedMetaKey), ("@self", nodeId)],
            cancellationToken).ConfigureAwait(false);
        return unchanged is SqliteScalarValue { Value: 1L };
    }

    private static string ListBootstrapObjects(bool isPlatform)
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=False");
        conn.Open();
        using var create = conn.CreateCommand();
        create.CommandText = isPlatform
            ? $"{DatabaseBootstrapSql}\n{ReplicationSchema.BootstrapSql}\n{ReplicationSchema.PlatformBootstrapSql}"
            : $"{DatabaseBootstrapSql}\n{ReplicationSchema.BootstrapSql}";
        create.ExecuteNonQuery();
        using var list = conn.CreateCommand();
        list.CommandText = "SELECT DISTINCT name FROM sqlite_schema WHERE name NOT LIKE 'sqlite\\_%' ESCAPE '\\';";
        using var reader = list.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return JsonSerializer.Serialize(names, EngineJson.Options);
    }
}

using Microsoft.Data.Sqlite;
using TerraScale.Engine;

namespace TerraScale.TearHost;

public static class SlowSteps
{
    private const string AddRows =
        "CREATE TABLE slow_rows (x INTEGER); WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 450) INSERT INTO slow_rows SELECT x FROM c;";

    public static async Task AddAsync(string directory, string collection)
    {
        var path = Directory.GetFiles(directory, EngineHelpers.DatabaseKey + "*.db", SearchOption.AllDirectories).Single();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await RunAsync(connection, AddRows).ConfigureAwait(false);
            foreach (var table in new[] { "_ts_oplog", Identifiers.CollectionTable(collection), Identifiers.FtsTable(collection) + "_content" })
            {
                await RunAsync(connection, Trigger(table, "INSERT")).ConfigureAwait(false);
                await RunAsync(connection, Trigger(table, "UPDATE")).ConfigureAwait(false);
            }
        }
    }

    private static string Trigger(string table, string change) =>
        $"CREATE TRIGGER \"slow_{change}_{table}\" BEFORE {change} ON \"{table}\" BEGIN SELECT count(*) FROM slow_rows a, slow_rows b WHERE a.x * b.x % 7 = 3; END;";

    private static async Task RunAsync(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}

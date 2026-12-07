using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Webhooks;

public readonly record struct WebhookCursor(long Seq, long RestoreEpoch);

public sealed record WebhookOutboxState(
    DateTimeOffset? StartedAt,
    DateTimeOffset? BootedAt,
    bool StoppedCleanly,
    IReadOnlyDictionary<string, WebhookCursor> Cursors,
    IReadOnlyDictionary<string, string> KnownHooks);

public sealed record WebhookOutboxChanges(
    IReadOnlyDictionary<string, WebhookCursor?> Cursors,
    IReadOnlyDictionary<string, string?> Hooks,
    IReadOnlyDictionary<string, string> Meta);

public readonly record struct WebhookCursorsSaved(int Rows);

public readonly union WebhookOutboxLoadOutcome(WebhookOutboxState, WebhookStorageFailure);

public readonly union WebhookCursorsSaveOutcome(WebhookCursorsSaved, WebhookStorageFailure);

public sealed class WebhookOutboxCursors
{
    public const string FileName = "webhooks-outbox.sqlite";

    public const string StartedAtKey = "started_at";

    public const string BootedAtKey = "booted_at";

    public const string CleanStopKey = "clean_stop";

    private const string SchemaSql = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS outbox_cursors (
            database_key TEXT PRIMARY KEY NOT NULL,
            seq INTEGER NOT NULL,
            restore_epoch INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS outbox_hooks (
            webhook_id TEXT PRIMARY KEY NOT NULL,
            project_id TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS outbox_meta (
            key TEXT PRIMARY KEY NOT NULL,
            value TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private const string UpsertCursorSql = """
        INSERT INTO outbox_cursors (database_key, seq, restore_epoch) VALUES (@key, @seq, @epoch)
        ON CONFLICT(database_key) DO UPDATE SET seq = excluded.seq, restore_epoch = excluded.restore_epoch;
        """;

    private const string UpsertHookSql = """
        INSERT INTO outbox_hooks (webhook_id, project_id) VALUES (@key, @project)
        ON CONFLICT(webhook_id) DO UPDATE SET project_id = excluded.project_id;
        """;

    private const string UpsertMetaSql = """
        INSERT INTO outbox_meta (key, value) VALUES (@key, @value)
        ON CONFLICT(key) DO UPDATE SET value = excluded.value;
        """;

    private readonly string _connectionString;

    public WebhookOutboxCursors(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5,
        }.ToString();
    }

    public async ValueTask<WebhookOutboxLoadOutcome> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using (var schema = connection.CreateCommand())
            {
                schema.CommandText = SchemaSql;
                await schema.ExecuteNonQueryAsync(cancellationToken);
            }

            var cursors = new Dictionary<string, WebhookCursor>(StringComparer.Ordinal);
            await using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT database_key, seq, restore_epoch FROM outbox_cursors;";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cursors[reader.GetString(0)] = new WebhookCursor(reader.GetInt64(1), reader.GetInt64(2));
                }
            }

            var hooks = new Dictionary<string, string>(StringComparer.Ordinal);
            await using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT webhook_id, project_id FROM outbox_hooks;";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    hooks[reader.GetString(0)] = reader.GetString(1);
                }
            }

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            await using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT key, value FROM outbox_meta;";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    meta[reader.GetString(0)] = reader.GetString(1);
                }
            }

            return new WebhookOutboxState(
                ReadTimestamp(meta, StartedAtKey),
                ReadTimestamp(meta, BootedAtKey),
                meta.TryGetValue(CleanStopKey, out var clean) && string.Equals(clean, "1", StringComparison.Ordinal),
                cursors,
                hooks);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new WebhookStorageFailure($"Webhook outbox cursors unavailable: {ex.Message}");
        }
    }

    public async ValueTask<WebhookCursorsSaveOutcome> SaveAsync(WebhookOutboxChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var rows = 0;
            foreach (var (key, cursor) in changes.Cursors)
            {
                rows += cursor is { } value
                    ? await ExecuteAsync(connection, transaction, UpsertCursorSql, key, ("@seq", value.Seq), ("@epoch", value.RestoreEpoch), cancellationToken)
                    : await ExecuteAsync(connection, transaction, "DELETE FROM outbox_cursors WHERE database_key = @key;", key, null, null, cancellationToken);
            }

            foreach (var (hookId, projectId) in changes.Hooks)
            {
                rows += projectId is { } project
                    ? await ExecuteAsync(connection, transaction, UpsertHookSql, hookId, ("@project", project), null, cancellationToken)
                    : await ExecuteAsync(connection, transaction, "DELETE FROM outbox_hooks WHERE webhook_id = @key;", hookId, null, null, cancellationToken);
            }

            foreach (var (key, value) in changes.Meta)
            {
                rows += await ExecuteAsync(connection, transaction, UpsertMetaSql, key, ("@value", value), null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new WebhookCursorsSaved(rows);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new WebhookStorageFailure($"Webhook outbox cursors could not be saved: {ex.Message}");
        }
    }

    public static string FormatMeta(DateTimeOffset value) => WebhookStore.FormatTimestamp(value);

    private static async ValueTask<int> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string key,
        (string Name, object Value)? first,
        (string Name, object Value)? second,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("@key", key);
        if (first is { } a)
        {
            command.Parameters.AddWithValue(a.Name, a.Value);
        }

        if (second is { } b)
        {
            command.Parameters.AddWithValue(b.Name, b.Value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DateTimeOffset? ReadTimestamp(Dictionary<string, string> meta, string key) =>
        meta.TryGetValue(key, out var raw)
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var pragmas = connection.CreateCommand();
            pragmas.CommandText = "PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
            await pragmas.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

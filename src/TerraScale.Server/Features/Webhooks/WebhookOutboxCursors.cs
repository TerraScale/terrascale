using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Webhooks;

public readonly record struct WebhookCursor(long Seq, long RestoreEpoch);

public sealed record WebhookOutboxState(DateTimeOffset? StartedAt, IReadOnlyDictionary<string, WebhookCursor> Cursors);

public readonly record struct WebhookCursorsSaved(int Rows);

public readonly union WebhookOutboxLoadOutcome(WebhookOutboxState, WebhookStorageFailure);

public readonly union WebhookCursorsSaveOutcome(WebhookCursorsSaved, WebhookStorageFailure);

public sealed class WebhookOutboxCursors
{
    public const string FileName = "webhooks-outbox.sqlite";

    private const string StartedAtKey = "started_at";

    private const string SchemaSql = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS outbox_cursors (
            database_key TEXT PRIMARY KEY NOT NULL,
            seq INTEGER NOT NULL,
            restore_epoch INTEGER NOT NULL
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

            await using var meta = connection.CreateCommand();
            meta.CommandText = "SELECT value FROM outbox_meta WHERE key = @key;";
            meta.Parameters.AddWithValue("@key", StartedAtKey);
            var started = await meta.ExecuteScalarAsync(cancellationToken) is string raw
                && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed
                    : (DateTimeOffset?)null;
            return new WebhookOutboxState(started, cursors);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new WebhookStorageFailure($"Webhook outbox cursors unavailable: {ex.Message}");
        }
    }

    public ValueTask<WebhookCursorsSaveOutcome> StartAsync(DateTimeOffset startedAt, IReadOnlyDictionary<string, WebhookCursor> cursors, CancellationToken cancellationToken) =>
        WriteAsync(cursors.Select(static pair => KeyValuePair.Create(pair.Key, (WebhookCursor?)pair.Value)), startedAt, cancellationToken);

    public ValueTask<WebhookCursorsSaveOutcome> SaveAsync(IReadOnlyDictionary<string, WebhookCursor?> changes, CancellationToken cancellationToken) =>
        WriteAsync(changes, null, cancellationToken);

    private async ValueTask<WebhookCursorsSaveOutcome> WriteAsync(
        IEnumerable<KeyValuePair<string, WebhookCursor?>> changes,
        DateTimeOffset? startedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var rows = 0;
            foreach (var (key, cursor) in changes)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("@key", key);
                if (cursor is { } value)
                {
                    command.CommandText = UpsertCursorSql;
                    command.Parameters.AddWithValue("@seq", value.Seq);
                    command.Parameters.AddWithValue("@epoch", value.RestoreEpoch);
                }
                else
                {
                    command.CommandText = "DELETE FROM outbox_cursors WHERE database_key = @key;";
                }

                rows += await command.ExecuteNonQueryAsync(cancellationToken);
            }

            if (startedAt is { } started)
            {
                await using var meta = connection.CreateCommand();
                meta.Transaction = transaction;
                meta.CommandText = "INSERT INTO outbox_meta (key, value) VALUES (@key, @value) ON CONFLICT(key) DO NOTHING;";
                meta.Parameters.AddWithValue("@key", StartedAtKey);
                meta.Parameters.AddWithValue("@value", WebhookStore.FormatTimestamp(started));
                await meta.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new WebhookCursorsSaved(rows);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new WebhookStorageFailure($"Webhook outbox cursors could not be saved: {ex.Message}");
        }
    }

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

using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string QueueLineMarksSql = $"""
        SELECT COALESCE((SELECT value FROM _ts_meta WHERE key = '{QueueStore.LinesAuthorMetaKey}'), ''),
               EXISTS (SELECT 1 FROM sqlite_schema WHERE name = '_ts_queues' AND type = 'table');
        """;

    private const string StampQueueLinesSql = $"""
        INSERT INTO _ts_meta (key, value) VALUES ('{QueueStore.LinesSinceMetaKey}', @now) ON CONFLICT(key) DO NOTHING;
        INSERT INTO _ts_meta (key, value) VALUES ('{QueueStore.LinesAuthorMetaKey}', @author) ON CONFLICT(key) DO UPDATE SET value = excluded.value;
        """;

    private const string RestartUntrackedQueuesSql = $"""
        UPDATE _ts_meta SET value = @now WHERE key = '{QueueStore.LinesSinceMetaKey}' AND EXISTS (SELECT 1 FROM _ts_queue_origins WHERE last_version < 0);
        """;

    private readonly record struct QueueLineMarks(string Author, bool HasQueues);

    private async ValueTask<StorageFailure?> OwnQueueLinesAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var read = await SqliteAdapter.QueryAsync(conn, null, QueueLineMarksSql, [], static reader => new QueueLineMarks(reader.GetString(0), reader.GetBoolean(1)), cancellationToken).ConfigureAwait(false);
        if (read is not IReadOnlyList<QueueLineMarks> { Count: 1 } marks)
        {
            return QueryFailure(read);
        }

        if (string.Equals(marks[0].Author, nodeId, StringComparison.Ordinal))
        {
            return null;
        }

        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var failure = marks[0] is { Author.Length: > 0, HasQueues: true }
            ? EnsureQueueSchema(conn, tx) ?? await TakeOverQueueLinesAsync(conn, tx, marks[0].Author, cancellationToken).ConfigureAwait(false)
            : null;
        return failure
            ?? await StampQueueLinesAsync(conn, tx, nodeId, cancellationToken).ConfigureAwait(false)
            ?? MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<StorageFailure?> TakeOverQueueLinesAsync(SqliteConnection conn, SqliteTransaction tx, string author, CancellationToken cancellationToken) =>
        await StampQueueLinesAsync(conn, tx, author, cancellationToken).ConfigureAwait(false)
        ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, RestartUntrackedQueuesSql, [("@now", QueueLineNow())], cancellationToken).ConfigureAwait(false))
        ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, QueueStore.TakeOverLinesSql, [("@author", author)], cancellationToken).ConfigureAwait(false));

    private async ValueTask<StorageFailure?> StampQueueLinesAsync(SqliteConnection conn, SqliteTransaction tx, string author, CancellationToken cancellationToken) =>
        MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, StampQueueLinesSql, [("@now", QueueLineNow()), ("@author", author)], cancellationToken).ConfigureAwait(false));

    private string QueueLineNow() => Math.Max(Clock.Current(), timeProvider.GetUtcNow().ToUnixTimeMilliseconds() << HlcLogicalBits).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

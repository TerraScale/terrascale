using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record LocalConsumerMark(long Seq, long RestoreEpoch, string State, DateTimeOffset StartedAt);

public sealed record LocalConsumerPosition(string DatabaseKey, string Consumer, LocalConsumerMark? Mark, long RestoreEpoch);

public sealed record LocalConsumerBatch(LocalConsumerPosition Position, OpLogBatch? Batch);

public sealed record LocalConsumerAdvance(
    string DatabaseKey,
    string Consumer,
    LocalConsumerMark? Expected,
    long RestoreEpoch,
    long Seq,
    string? OpId,
    string State,
    DateTimeOffset StartedAt);

public readonly record struct LocalConsumerAdvanced(string DatabaseKey, string Consumer, long Seq);

public readonly record struct LocalConsumerMoved(string DatabaseKey, string Consumer);

public readonly record struct LocalConsumerRetired(string DatabaseKey, string Consumer);

public readonly union LocalConsumerRetireOutcome(LocalConsumerRetired, DatabaseNotLocal, StorageFailure);

public readonly union LocalConsumerReadOutcome(LocalConsumerPosition, DatabaseNotLocal, StorageFailure);

public readonly union LocalConsumerBatchOutcome(LocalConsumerBatch, DatabaseNotLocal, StorageFailure);

public readonly union LocalConsumerAdvanceOutcome(LocalConsumerAdvanced, LocalConsumerMoved, DatabaseNotLocal, StorageFailure);

public sealed partial class DocumentEngine
{
    private const int MaxForgottenConsumersTracked = 16_384;

    private readonly ConcurrentDictionary<string, byte> _foreignConsumersForgotten = new(StringComparer.Ordinal);

    private readonly union LocalConsumerWriteOutcome(LocalConsumerAdvanced, LocalConsumerMoved, StorageFailure);

    private const string ReadLocalConsumerSql =
        "SELECT seq, restore_epoch, state, started_at FROM _ts_local_consumers WHERE consumer = @consumer AND node_id = @node;";

    private const string RetireLocalConsumerSql = "DELETE FROM _ts_local_consumers WHERE consumer = @consumer;";

    private const string ForgetForeignConsumersSql = "DELETE FROM _ts_local_consumers WHERE node_id <> @node;";

    private const string AdvanceLocalConsumerSql = """
        INSERT INTO _ts_local_consumers (consumer, node_id, seq, restore_epoch, state, started_at, updated_at)
        SELECT @consumer, @node, @seq, @epoch, @state, @started, @now
        WHERE (@opId IS NULL OR EXISTS (SELECT 1 FROM _ts_oplog WHERE seq = @seq AND op_id = @opId))
          AND CASE WHEN @expectedSeq IS NULL
              THEN NOT EXISTS (SELECT 1 FROM _ts_local_consumers WHERE consumer = @consumer AND node_id = @node)
              ELSE EXISTS (SELECT 1 FROM _ts_local_consumers
                           WHERE consumer = @consumer AND node_id = @node AND seq = @expectedSeq AND restore_epoch = @expectedEpoch)
              END
        ON CONFLICT(consumer, node_id) DO UPDATE SET
            seq = excluded.seq, restore_epoch = excluded.restore_epoch, state = excluded.state, updated_at = excluded.updated_at;
        """;

    public async ValueTask<LocalConsumerReadOutcome> ReadLocalConsumerAsync(string databaseKey, string consumer, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunReadLocalConsumerAsync(conn, databaseKey, consumer, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<LocalConsumerBatchOutcome> ReadLocalConsumerAndPullOpLogAsync(
        string databaseKey,
        string consumer,
        Func<LocalConsumerPosition, long?> resolveAfterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        ArgumentNullException.ThrowIfNull(resolveAfterSeq);
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunReadLocalConsumerAndPullOpLogAsync(conn, databaseKey, consumer, resolveAfterSeq, Math.Max(1, limit), maxPayloadBytes, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<LocalConsumerAdvanceOutcome> AdvanceLocalConsumerAsync(LocalConsumerAdvance advance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(advance);
        ArgumentException.ThrowIfNullOrWhiteSpace(advance.Consumer);
        var opened = await OpenLocalAsync(advance.DatabaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunAdvanceLocalConsumerAsync(conn, advance, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<LocalConsumerRetireOutcome> RetireLocalConsumerAsync(string databaseKey, string consumer, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunRetireLocalConsumerAsync(conn, databaseKey, consumer, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<LocalConsumerRetireOutcome> RunRetireLocalConsumerAsync(SqliteConnection conn, string databaseKey, string consumer, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var deleted = await SqliteAdapter.ExecuteAsync(conn, null, RetireLocalConsumerSql, [("@consumer", consumer)], cancellationToken).ConfigureAwait(false);
            return MapLocalConsumerWriteFailure(deleted) is { } failure ? failure : new LocalConsumerRetired(databaseKey, consumer);
        }
    }

    private async ValueTask<LocalConsumerReadOutcome> RunReadLocalConsumerAsync(SqliteConnection conn, string databaseKey, string consumer, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                ReadLocalConsumerSql,
                [("@consumer", consumer), ("@node", nodeId)],
                static reader => new LocalConsumerMark(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), QueryCompiler.ParseTimestamp(reader.GetString(3))),
                cancellationToken).ConfigureAwait(false);
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<LocalConsumerMark> marks => epoch switch
                {
                    long restoreEpoch => new LocalConsumerPosition(databaseKey, consumer, marks.Count > 0 ? marks[0] : null, restoreEpoch),
                    StorageFailure failure => failure,
                },
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<LocalConsumerBatchOutcome> RunReadLocalConsumerAndPullOpLogAsync(
        SqliteConnection conn,
        string databaseKey,
        string consumer,
        Func<LocalConsumerPosition, long?> resolveAfterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                ReadLocalConsumerSql,
                [("@consumer", consumer), ("@node", nodeId)],
                static reader => new LocalConsumerMark(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), QueryCompiler.ParseTimestamp(reader.GetString(3))),
                cancellationToken).ConfigureAwait(false);
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            LocalConsumerReadOutcome readOutcome = rows switch
            {
                IReadOnlyList<LocalConsumerMark> marks => epoch switch
                {
                    long restoreEpoch => new LocalConsumerPosition(databaseKey, consumer, marks.Count > 0 ? marks[0] : null, restoreEpoch),
                    StorageFailure failure => failure,
                },
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            if (readOutcome is not LocalConsumerPosition position)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return readOutcome switch
                {
                    DatabaseNotLocal notLocal => notLocal,
                    StorageFailure failure => failure,
                    LocalConsumerPosition => new StorageFailure("Local consumer position could not be resolved."),
                };
            }

            var afterSeq = resolveAfterSeq(position);
            if (afterSeq is not { } seq)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new LocalConsumerBatch(position, null);
            }

            var pulled = await ReadPullBatchAsync(conn, tx, databaseKey, seq, limit, maxPayloadBytes, cancellationToken).ConfigureAwait(false);
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return pulled switch
            {
                OpLogBatch batch => new LocalConsumerBatch(position, batch),
                StorageFailure failure => failure,
            };
        }
    }

    private async ValueTask<LocalConsumerAdvanceOutcome> RunAdvanceLocalConsumerAsync(SqliteConnection conn, LocalConsumerAdvance advance, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
            {
                return refused;
            }

            await using var tx = opened;
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            var written = epoch switch
            {
                long current when current == advance.RestoreEpoch => await WriteLocalConsumerAsync(conn, tx, advance, cancellationToken).ConfigureAwait(false),
                long => new LocalConsumerMoved(advance.DatabaseKey, advance.Consumer),
                StorageFailure failure => failure,
            };
            return written switch
            {
                LocalConsumerAdvanced advanced => MapLocalConsumerWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } failure
                    ? failure
                    : advanced,
                LocalConsumerMoved moved => await RollbackConsumerAsync(tx, moved).ConfigureAwait(false),
                StorageFailure failure => await RollbackConsumerAsync(tx, failure).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<LocalConsumerAdvanceOutcome> RollbackConsumerAsync(SqliteTransaction tx, LocalConsumerAdvanceOutcome outcome)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return outcome;
    }

    private async ValueTask<LocalConsumerWriteOutcome> WriteLocalConsumerAsync(SqliteConnection conn, SqliteTransaction tx, LocalConsumerAdvance advance, CancellationToken cancellationToken)
    {
        var forgetKey = string.Create(CultureInfo.InvariantCulture, $"{advance.DatabaseKey}\0{advance.RestoreEpoch}");
        if (advance.Expected is null || !_foreignConsumersForgotten.ContainsKey(forgetKey))
        {
            var forgotten = await SqliteAdapter.ExecuteAsync(conn, tx, ForgetForeignConsumersSql, [("@node", nodeId)], cancellationToken).ConfigureAwait(false);
            if (MapLocalConsumerWriteFailure(forgotten) is { } forgetFailure)
            {
                return forgetFailure;
            }

            if (_foreignConsumersForgotten.Count >= MaxForgottenConsumersTracked)
            {
                _foreignConsumersForgotten.Clear();
            }

            _foreignConsumersForgotten.TryAdd(forgetKey, 0);
        }

        var written = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            AdvanceLocalConsumerSql,
            [
                ("@consumer", advance.Consumer),
                ("@node", nodeId),
                ("@seq", advance.Seq),
                ("@epoch", advance.RestoreEpoch),
                ("@state", advance.State),
                ("@started", QueryCompiler.FormatTimestamp(advance.StartedAt)),
                ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow())),
                ("@opId", advance.OpId),
                ("@expectedSeq", advance.Expected?.Seq),
                ("@expectedEpoch", advance.Expected?.RestoreEpoch),
            ],
            cancellationToken).ConfigureAwait(false);
        return written switch
        {
            int rows when rows > 0 => new LocalConsumerAdvanced(advance.DatabaseKey, advance.Consumer, advance.Seq),
            int => new LocalConsumerMoved(advance.DatabaseKey, advance.Consumer),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static StorageFailure? MapLocalConsumerWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}

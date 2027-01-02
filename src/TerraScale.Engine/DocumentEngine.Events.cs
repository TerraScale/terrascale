using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record DatabaseOpenedEvent(string DatabaseKey, bool Hydrated);

public sealed record DatabaseDeletedEvent(string DatabaseKey, long Hlc, bool Remote);

public sealed record DatabaseCreatedEvent(string DatabaseKey);

public sealed record DatabaseRestoredEvent(string DatabaseKey, long RestoreEpoch, long LastSeq);

public sealed record ListenerFault(Delegate Listener, string DatabaseKey, Exception Exception);

public sealed partial class DocumentEngine
{
    private const string RestoreEpochMetaKey = "restore_epoch";

    private readonly Lock _listenerLock = new();
    private Action<CommittedOpBatch>[] _localCommitListeners = [];
    private Action<CommittedOpBatch>[] _remoteApplyListeners = [];
    private Action<string>[] _remoteSupersededListeners = [];
    private Action<DatabaseOpenedEvent>[] _openedListeners = [];
    private Action<DatabaseCreatedEvent>[] _createdListeners = [];
    private Action<DatabaseDeletedEvent>[] _deletedListeners = [];
    private Action<DatabaseRestoredEvent>[] _restoredListeners = [];

    public Action<ListenerFault>? ListenerFaulted { get; set; }

    internal bool HasLocalCommitListeners => Volatile.Read(ref _localCommitListeners).Length > 0;

    public IDisposable AddLocalCommitListener(Action<CommittedOpBatch> listener) =>
        Subscribe(ref _localCommitListeners, listener);

    public IDisposable AddRemoteApplyListener(Action<CommittedOpBatch> listener) =>
        Subscribe(ref _remoteApplyListeners, listener);

    public IDisposable AddRemoteSupersededListener(Action<string> listener) =>
        Subscribe(ref _remoteSupersededListeners, listener);

    public IDisposable AddDatabaseOpenedListener(Action<DatabaseOpenedEvent> listener) =>
        Subscribe(ref _openedListeners, listener);

    public IDisposable AddDatabaseCreatedListener(Action<DatabaseCreatedEvent> listener) =>
        Subscribe(ref _createdListeners, listener);

    public IDisposable AddDatabaseDeletedListener(Action<DatabaseDeletedEvent> listener) =>
        Subscribe(ref _deletedListeners, listener);

    public IDisposable AddDatabaseRestoredListener(Action<DatabaseRestoredEvent> listener) =>
        Subscribe(ref _restoredListeners, listener);

    private const string DatabaseChangeFeedSql = $"""
        SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, {OpLogPayload.Read}, created_at
        FROM _ts_oplog
        WHERE seq > @after AND superseded = 0
          AND kind IN (@insert, @update, @upsert, @delete)
        ORDER BY seq ASC
        LIMIT @limit;
        """;

    private const string CollectionChangeFeedSql = $"""
        SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, {OpLogPayload.Read}, created_at
        FROM _ts_oplog
        WHERE collection = @collection AND seq > @after AND superseded = 0
          AND kind IN (@insert, @update, @upsert, @delete)
        ORDER BY seq ASC
        LIMIT @limit;
        """;

    public async ValueTask<ChangeFeedOutcome> ReadChangeFeedSinceAsync(
        string databaseKey,
        string? collection,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || (collection is not null && !Identifiers.IsValidName(collection)) || !Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new ChangeFeedPage([], 0, 0);
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => new ChangeFeedPage([], 0, 0),
            SqliteConnection conn => await RunChangeFeedQueryAsync(
                conn,
                collection is null ? DatabaseChangeFeedSql : CollectionChangeFeedSql,
                [
                    ("@collection", collection ?? string.Empty),
                    ("@after", afterSeq),
                    ("@insert", OpLogKinds.DocumentInsert),
                    ("@update", OpLogKinds.DocumentUpdate),
                    ("@upsert", OpLogKinds.DocumentUpsert),
                    ("@delete", OpLogKinds.DocumentDelete),
                    ("@limit", limit),
                ],
                cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ChangeFeedOutcome> RunChangeFeedQueryAsync(
        SqliteConnection conn,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var rows = await SqliteAdapter.QueryAsync(conn, tx, sql, parameters, ReadOpLogEntry, cancellationToken).ConfigureAwait(false);
            var floor = await ReadMetaLongAsync(conn, tx, CompactedThroughMetaKey, cancellationToken).ConfigureAwait(false);
            var stats = await ReadOpLogStatsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<OpLogEntry> entries => (floor, stats) switch
                {
                    (long compactedThrough, OpLogStats current) => new ChangeFeedPage(entries, compactedThrough, current.LastSeq),
                    (StorageFailure failure, _) => failure,
                    (_, StorageFailure failure) => failure,
                },
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static OpLogEntry ReadOpLogEntry(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt64(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        PayloadCodec.DecodeStringOrRaw(reader.GetValue(7)),
        reader.GetString(8));

    private SqliteWriteOutcome RaiseLocalCommit(string databaseKey, List<OpLogEntry> entries, int rows, long restoreEpoch)
    {
        if (entries.Count > 0)
        {
            Raise(Volatile.Read(ref _localCommitListeners), databaseKey, new CommittedOpBatch(databaseKey, entries) { RestoreEpoch = restoreEpoch });
        }

        return rows;
    }

    private void RaiseRemoteApplied(string databaseKey, IReadOnlyList<OpLogEntry> applied, IReadOnlySet<long> seqsChangingOtherRows)
    {
        if (applied.Count > 0)
        {
            Raise(Volatile.Read(ref _remoteApplyListeners), databaseKey, new CommittedOpBatch(databaseKey, applied) { SeqsChangingOtherRows = seqsChangingOtherRows });
        }
    }

    private void RaiseRemoteSuperseded(RemoteBatchTally tally)
    {
        if (tally.LoggedSuperseded)
        {
            Raise(Volatile.Read(ref _remoteSupersededListeners), tally.DatabaseKey, tally.DatabaseKey);
        }
    }

    private void RaiseDatabaseOpened(DatabaseOpenedEvent opened)
    {
        BumpDatabaseWriteEpoch(opened.DatabaseKey);
        Raise(Volatile.Read(ref _openedListeners), opened.DatabaseKey, opened);
    }

    private void RaiseDatabaseDeleted(DatabaseDeletedEvent deleted)
    {
        BumpDatabaseWriteEpoch(deleted.DatabaseKey);
        Raise(Volatile.Read(ref _deletedListeners), deleted.DatabaseKey, deleted);
    }

    private void RaiseDatabaseRestored(DatabaseRestoredEvent restored)
    {
        BumpDatabaseWriteEpoch(restored.DatabaseKey);
        Raise(Volatile.Read(ref _restoredListeners), restored.DatabaseKey, restored);
    }

    private void Raise<T>(Action<T>[] listeners, string databaseKey, T value)
    {
        for (var i = 0; i < listeners.Length; i++)
        {
            try
            {
                listeners[i](value);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    ReportFault(new ListenerFault(listeners[i], databaseKey, ex));
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private void ReportFault(ListenerFault fault)
    {
        try
        {
            ListenerFaulted?.Invoke(fault);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"A listener fault could not be reported: {ex.GetType().Name}.");
        }
    }

    private Subscription Subscribe<T>(ref Action<T>[] listeners, Action<T> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_listenerLock)
        {
            listeners = [.. listeners, listener];
        }

        return new Subscription(this, listener);
    }

    private void Unsubscribe(Delegate listener)
    {
        lock (_listenerLock)
        {
            _localCommitListeners = Without(_localCommitListeners, listener);
            _remoteApplyListeners = Without(_remoteApplyListeners, listener);
            _remoteSupersededListeners = Without(_remoteSupersededListeners, listener);
            _openedListeners = Without(_openedListeners, listener);
            _deletedListeners = Without(_deletedListeners, listener);
            _restoredListeners = Without(_restoredListeners, listener);
        }
    }

    private static Action<T>[] Without<T>(Action<T>[] listeners, Delegate listener)
    {
        var index = Array.IndexOf(listeners, listener);
        if (index < 0)
        {
            return listeners;
        }

        var next = new Action<T>[listeners.Length - 1];
        Array.Copy(listeners, 0, next, 0, index);
        Array.Copy(listeners, index + 1, next, index, listeners.Length - index - 1);
        return next;
    }

    private static async ValueTask<PeerCursorOutcome> ReadMetaLongAsync(SqliteConnection conn, SqliteTransaction? tx, string key, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            MetaValueSql,
            [("@key", key)],
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> found when found.Count > 0 && long.TryParse(found[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            IReadOnlyList<string> found when found.Count > 0 => new StorageFailure($"Meta value '{key}' is not an integer."),
            IReadOnlyList<string> => 0L,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static ValueTask<SqliteWriteOutcome> WriteMetaAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        string key,
        string value,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            transaction,
            "INSERT INTO _ts_meta (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            [("@key", key), ("@value", value)],
            cancellationToken);

    private sealed class Subscription(DocumentEngine engine, Delegate listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                engine.Unsubscribe(listener);
            }
        }
    }
}

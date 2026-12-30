using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxDrainHolds = 256;

    private const string UpsertBacklogRegistrySql = """
        INSERT INTO _ts_replication_backlogs (database_key, parked, dead_letters, updated_at) VALUES (@key, @parked, @letters, @now)
        ON CONFLICT(database_key) DO UPDATE SET parked = excluded.parked, dead_letters = excluded.dead_letters, updated_at = excluded.updated_at;
        """;

    private const string DeleteBacklogRegistrySql = "DELETE FROM _ts_replication_backlogs WHERE database_key = @key;";

    private readonly ConcurrentDictionary<string, byte> _parkedDrainRequests = new(StringComparer.Ordinal);

    private readonly Channel<string> _parkedDrainChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    private readonly ConcurrentDictionary<string, byte> _draining = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, (int Parked, int DeadLetters)> _persistedBacklogs = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, long> _tombstoneEpochs = new(StringComparer.Ordinal);

    private readonly record struct DrainHold(int Applied, bool MoreDue);

    private readonly record struct DrainStopped;

    private readonly union DrainHoldOutcome(DrainHold, DrainStopped, StorageFailure);

    public bool HasParkedBacklog(string databaseKey) =>
        _databaseBacklogs.TryGetValue(databaseKey, out var backlog) && backlog.Parked > 0;

    public IReadOnlyList<string> GetMissingBacklogDatabases()
    {
        List<string>? missing = null;
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            if (backlog.Parked + backlog.DeadLetters > 0
                && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
                && !DatabaseExists(databaseKey))
            {
                (missing ??= []).Add(databaseKey);
            }
        }

        return missing is null ? [] : missing;
    }

    public IReadOnlyList<string> GetParkedBacklogDatabases()
    {
        List<string>? keys = null;
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            if (backlog.Parked > 0)
            {
                (keys ??= []).Add(databaseKey);
            }
        }

        if (DatabaseExists(SystemDatabaseKey) && (keys is null || !keys.Contains(SystemDatabaseKey)))
        {
            (keys ??= []).Add(SystemDatabaseKey);
        }

        return keys is null ? [] : keys;
    }

    public async ValueTask<bool> ForgetMissingBacklogAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            return false;
        }

        var forgotten = false;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!DatabaseExists(databaseKey) && (_databaseBacklogs.ContainsKey(databaseKey) || _persistedBacklogs.ContainsKey(databaseKey)))
            {
                ForgetReplicationBacklog(databaseKey);
                forgotten = true;
            }
        }

        if (forgotten)
        {
            await SyncBacklogRegistryAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        }

        return forgotten;
    }

    public async ValueTask<string> WaitForParkedDrainRequestAsync(CancellationToken cancellationToken)
    {
        var databaseKey = await _parkedDrainChannel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        _parkedDrainRequests.TryRemove(databaseKey, out _);
        return databaseKey;
    }

    public async ValueTask<DrainParkedOutcome> DrainParkedBacklogAsync(CancellationToken cancellationToken = default)
    {
        var total = new ParkedOpsDrained(0, 0, true);
        StorageFailure? firstFailure = null;
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            if (backlog.Parked == 0 || !DatabaseExists(databaseKey))
            {
                continue;
            }

            var drained = await DrainParkedOpsAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            switch (drained)
            {
                case ParkedOpsDrained done:
                    total = new ParkedOpsDrained(total.Applied + done.Applied, total.Holds + done.Holds, total.Complete && done.Complete);
                    break;
                case StorageFailure failure:
                    firstFailure ??= new StorageFailure($"{databaseKey}: {failure.Detail}");
                    break;
            }
        }

        return firstFailure is { } stopped ? stopped : total;
    }

    public async ValueTask<DrainParkedOutcome> DrainParkedOpsAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey) || !_draining.TryAdd(databaseKey, 0))
        {
            return new ParkedOpsDrained(0, 0, false);
        }

        try
        {
            var applied = 0;
            for (var holds = 1; holds <= MaxDrainHolds; holds++)
            {
                var hold = await DrainHoldAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                switch (hold)
                {
                    case DrainHold done when done.MoreDue:
                        applied += done.Applied;
                        break;
                    case DrainHold done:
                        return new ParkedOpsDrained(applied + done.Applied, holds, true);
                    case DrainStopped:
                        return new ParkedOpsDrained(applied, holds, false);
                    case StorageFailure failure:
                        return failure;
                }
            }

            RequestParkedDrain(databaseKey);
            return new ParkedOpsDrained(applied, MaxDrainHolds, false);
        }
        finally
        {
            _draining.TryRemove(databaseKey, out _);
        }
    }

    public async ValueTask<StorageFailure?> PersistReplicationBacklogAsync(CancellationToken cancellationToken = default)
    {
        var upserts = new List<(string Key, int Parked, int DeadLetters)>();
        var deletes = new List<string>();
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            if (backlog.Parked + backlog.DeadLetters > 0
                && (!_persistedBacklogs.TryGetValue(databaseKey, out var stored) || stored != (backlog.Parked, backlog.DeadLetters)))
            {
                upserts.Add((databaseKey, backlog.Parked, backlog.DeadLetters));
            }
        }

        foreach (var databaseKey in _persistedBacklogs.Keys)
        {
            if (!_databaseBacklogs.TryGetValue(databaseKey, out var backlog) || backlog.Parked + backlog.DeadLetters == 0)
            {
                deletes.Add(databaseKey);
            }
        }

        if ((upserts.Count == 0 && deletes.Count == 0) || !DatabaseExists(SystemDatabaseKey))
        {
            return null;
        }

        return await WithSystemConnectionAsync(conn => WriteBacklogRegistryAsync(conn, upserts, deletes, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> WriteBacklogRegistryAsync(
        SqliteConnection conn,
        List<(string Key, int Parked, int DeadLetters)> upserts,
        List<string> deletes,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        StorageFailure? failure = null;
        for (var i = 0; failure is null && i < upserts.Count; i++)
        {
            var (key, parked, letters) = upserts[i];
            failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                UpsertBacklogRegistrySql,
                [("@key", key), ("@parked", parked), ("@letters", letters), ("@now", now)],
                cancellationToken).ConfigureAwait(false));
        }

        for (var i = 0; failure is null && i < deletes.Count; i++)
        {
            failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DeleteBacklogRegistrySql, [("@key", deletes[i])], cancellationToken).ConfigureAwait(false));
        }

        if (failure is not null)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        for (var i = 0; i < upserts.Count; i++)
        {
            _persistedBacklogs[upserts[i].Key] = (upserts[i].Parked, upserts[i].DeadLetters);
        }

        for (var i = 0; i < deletes.Count; i++)
        {
            _persistedBacklogs.TryRemove(deletes[i], out _);
        }

        return null;
    }

    private async ValueTask SyncBacklogRegistryAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var present = _databaseBacklogs.TryGetValue(databaseKey, out var backlog) && backlog.Parked + backlog.DeadLetters > 0;
        var persisted = _persistedBacklogs.TryGetValue(databaseKey, out var stored);
        var parkedSinceStored = present && persisted && stored.Parked == 0 && backlog.Parked > 0;
        if ((present == persisted && !parkedSinceStored) || !DatabaseExists(SystemDatabaseKey))
        {
            return;
        }

        List<(string Key, int Parked, int DeadLetters)> upserts = present ? [(databaseKey, backlog.Parked, backlog.DeadLetters)] : [];
        List<string> deletes = present ? [] : [databaseKey];
        await WithSystemConnectionAsync(conn => WriteBacklogRegistryAsync(conn, upserts, deletes, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask RegisterBeforeFirstParkAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_persistedBacklogs.ContainsKey(databaseKey)
            || string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
            || !DatabaseExists(SystemDatabaseKey))
        {
            return;
        }

        var letters = _databaseBacklogs.TryGetValue(databaseKey, out var backlog) ? backlog.DeadLetters : 0;
        List<(string Key, int Parked, int DeadLetters)> upserts = [(databaseKey, 1, letters)];
        await WithSystemConnectionAsync(conn => WriteBacklogRegistryAsync(conn, upserts, [], cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> LoadBacklogRegistryAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var loaded = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            "SELECT database_key, parked, dead_letters FROM _ts_replication_backlogs;",
            [],
            static reader => (Key: reader.GetString(0), Parked: reader.GetInt32(1), DeadLetters: reader.GetInt32(2)),
            cancellationToken).ConfigureAwait(false);
        if (loaded is not IReadOnlyList<(string Key, int Parked, int DeadLetters)> rows)
        {
            return loaded switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<(string Key, int Parked, int DeadLetters)> => null,
            };
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var (key, parked, letters) = rows[i];
            _persistedBacklogs.TryAdd(key, (parked, letters));
            _databaseBacklogs.TryAdd(key, new DatabaseBacklog(parked, letters, null));
            RequestParkedDrain(key);
        }

        return null;
    }

    private void RequestParkedDrain(string databaseKey)
    {
        if (_parkedDrainRequests.TryAdd(databaseKey, 0))
        {
            _parkedDrainChannel.Writer.TryWrite(databaseKey);
        }
    }

    private HydrateDbOutcome RequestDrainAfterHydrate(string databaseKey, HydrateDbOutcome outcome)
    {
        if (outcome is DbHydrated && _databaseBacklogs.ContainsKey(databaseKey))
        {
            RequestParkedDrain(databaseKey);
        }

        return outcome;
    }

    private async ValueTask<DrainHoldOutcome> DrainHoldAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var epoch = TombstoneEpoch(databaseKey);
        var read = await ReadReplicationTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (read is StorageFailure readFailure)
        {
            return readFailure;
        }

        var tombstoneHlc = read switch
        {
            long hlc => hlc,
            StorageFailure => 0L,
        };
        if (tombstoneHlc > 0)
        {
            var gate = await SettlePendingDeleteBeforeNewerOpsAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            switch (gate)
            {
                case StorageFailure pendingFailure:
                    return pendingFailure;
                case PendingDeleteBlocks:
                    return new DrainStopped();
            }
        }

        DrainHoldOutcome outcome;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            outcome = TombstoneEpoch(databaseKey) == epoch
                ? await DrainLockedAsync(databaseKey, tombstoneHlc, cancellationToken).ConfigureAwait(false)
                : new DrainStopped();
        }

        await SyncBacklogRegistryAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private async ValueTask<DrainHoldOutcome> DrainLockedAsync(string databaseKey, long tombstoneHlc, CancellationToken cancellationToken)
    {
        if (!DatabaseExists(databaseKey))
        {
            return new DrainStopped();
        }

        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("The database could not be opened."),
            };
        }

        var tally = new RemoteBatchTally(null) { DatabaseKey = databaseKey };
        tally.AnnounceTo(
            (applied, changing) => RaiseRemoteApplied(databaseKey, applied, changing),
            timeProvider,
            IsPlatformDatabaseKey(databaseKey) ? TimeSpan.Zero : RemoteAnnounceInterval);
        await using (conn)
        {
            try
            {
                var recorded = await RecordForgottenDeleteAsync(conn, databaseKey, tombstoneHlc, cancellationToken).ConfigureAwait(false);
                if (recorded is StorageFailure unrecorded)
                {
                    return unrecorded;
                }

                var border = recorded is long hlc ? hlc : tombstoneHlc;
                var backlog = await DrainRetryBacklogAsync(conn, databaseKey, tally, border, HoldRetryOps, cancellationToken).ConfigureAwait(false);
                var finalized = await FinalizeBatchAsync(conn, tally, null, 0, cancellationToken).ConfigureAwait(false);
                RecordStaleIncarnations(databaseKey, tally, finalized);
                await RefreshDatabaseBacklogAsync(conn, databaseKey, tally, backlog, cancellationToken).ConfigureAwait(false);
                return (finalized ?? tally.RetryFailure) is { } failure ? failure : new DrainHold(tally.AppliedEntries.Count, tally.MoreDue);
            }
            finally
            {
                tally.AnnouncePending();
                RaiseRemoteSuperseded(tally);
            }
        }
    }

    private ValueTask<PeerCursorOutcome> ReadReplicationTombstoneAsync(string databaseKey, CancellationToken cancellationToken) =>
        IsPlatformDatabaseKey(databaseKey)
            ? ValueTask.FromResult<PeerCursorOutcome>(0L)
            : ReadTombstoneHlcAsync(databaseKey, cancellationToken);

    private long TombstoneEpoch(string databaseKey) =>
        _tombstoneEpochs.TryGetValue(databaseKey, out var epoch) ? epoch : 0;

    private void BumpTombstoneEpoch(string databaseKey) =>
        _tombstoneEpochs.AddOrUpdate(databaseKey, 1, static (_, epoch) => epoch + 1);

    private void BumpTombstoneEpoch(OpLogEntry entry)
    {
        if (string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal)
            && EngineJson.ParseDatabaseDelete(entry.Payload ?? string.Empty) is DatabaseDeletePayload payload)
        {
            BumpTombstoneEpoch(payload.DatabaseKey);
        }
    }

    private static string ResolveParkedWaitKey(string key, OpLogEntry entry, RemoteOpDeferred deferred) =>
        key.Length == 0 && IsDocumentKind(entry.Kind) && OpLogApplier.IsUnknownSchemaFieldError(deferred.Reason)
            ? CollectionWaitKey(entry.Collection)
            : key;

    private async ValueTask<bool> RetryWokenParkedOpsAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        RetryBacklog backlog,
        int appliedBefore,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var applied = tally.AppliedEntries.GetRange(appliedBefore, tally.AppliedEntries.Count - appliedBefore);
        var schemaWoke = false;
        if (backlog.Parked)
        {
            HashSet<string>? schemaCollections = null;
            for (var i = 0; i < applied.Count; i++)
            {
                if (applied[i].Kind is OpLogKinds.CollectionAddField or OpLogKinds.CollectionCreate or OpLogKinds.CollectionDropField)
                {
                    (schemaCollections ??= new HashSet<string>(StringComparer.Ordinal)).Add(applied[i].Collection);
                }
            }

            if (schemaCollections is not null)
            {
                var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
                foreach (var collection in schemaCollections)
                {
                    var woken = await SqliteAdapter.ExecuteAsync(
                        conn,
                        null,
                        "UPDATE _ts_deferred_ops SET next_attempt_at = @now WHERE collection = @collection AND wait_key = '';",
                        [("@now", now), ("@collection", collection)],
                        cancellationToken).ConfigureAwait(false);
                    if (MapReplicationWriteFailure(woken) is { } failure)
                    {
                        tally.NoteRetryFailure(failure);
                        return false;
                    }
                    if (woken is int rows && rows > 0)
                    {
                        schemaWoke = true;
                    }
                }
            }
        }

        if (!tally.Waiters && !schemaWoke)
        {
            return false;
        }

        var wake = WakeKeys(applied);
        return await RetryParkedOpsAsync(conn, databaseKey, tally, wake, HoldRetryOps, tombstoneHlc, cancellationToken).ConfigureAwait(false);
    }
}

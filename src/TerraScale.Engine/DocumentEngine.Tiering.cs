using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DbHydrated(string DatabaseKey, long SizeBytes)
{
    public long? RestoreEpoch { get; init; }
}

public readonly record struct DbNotInColdStore(string DatabaseKey);

public readonly union HydrateDbOutcome(DbHydrated, DbNotInColdStore, StorageFailure);

public readonly record struct DbAlreadyLocal(string DatabaseKey);

public readonly union EnsureLocalOutcome(DbAlreadyLocal, DbHydrated, DbNotInColdStore, StorageFailure);

public readonly record struct EvictUploadVerified(string ObjectKey, long SizeBytes);

public readonly union EvictUploadOutcome(EvictUploadVerified, StorageFailure);

public readonly record struct DatabaseEvicted(string DatabaseKey, string ObjectKey, long SizeBytes, long LastSeq, long MaxHlc);

public readonly record struct EvictSkipped(string DatabaseKey, string Reason);

public readonly record struct EvictBusy(string DatabaseKey, int ActiveReaders);

public readonly union EvictDatabaseOutcome(DatabaseEvicted, EvictSkipped, EvictBusy, StorageFailure);

public sealed record SnapshotExportMeta(
    string DatabaseKey,
    long SizeBytes,
    long LastSeq,
    long MaxHlc,
    long RestoreEpoch,
    string Sha256);

public readonly record struct DatabaseRestored(string DatabaseKey, long RestoreEpoch, long LastSeq, long MaxHlc, long DiscardedWrites);

public enum RestoreKind
{
    OperatorRestore,
    Adoption,
    TieWinnerAdoption,
}

public readonly record struct RestoreAdmission(RestoreKind Kind, bool ReplacesSameEpoch, bool CountsDiscardedWrites)
{
    public static RestoreAdmission Operator => new(RestoreKind.OperatorRestore, ReplacesSameEpoch: false, CountsDiscardedWrites: false);

    public static RestoreAdmission Adoption(bool tieWinner) => new(tieWinner ? RestoreKind.TieWinnerAdoption : RestoreKind.Adoption, ReplacesSameEpoch: tieWinner, CountsDiscardedWrites: true);
}

public readonly record struct RestoreBusy(string DatabaseKey, int ActiveReaders);

public readonly record struct RestoreSuperseded(string DatabaseKey, long RestoreEpoch, long CurrentEpoch);

public readonly union RestoreDatabaseOutcome(DatabaseRestored, RestoreBusy, RestoreSuperseded, StorageFailure);

public sealed partial class DocumentEngine
{
    private const string RestoredHlcMetaKey = "restored_hlc";

    private const string RestoredByNodeMetaKey = "restored_by_node";

    private const string RestoredHlcStampSql = "INSERT INTO _ts_meta (key, value) VALUES (@restoredKey, @restored) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    private const string RestoredByNodeStampSql = "INSERT INTO _ts_meta (key, value) VALUES (@originKey, @origin) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    private const string RestoredByNodeForgetSql = "DELETE FROM _ts_meta WHERE key = @originKey;";

    private Func<string, string, CancellationToken, ValueTask<HydrateDbOutcome>>? _coldHydrator;
    private Func<DbHydrated, CancellationToken, ValueTask>? _hydrationInstalled;

    private string TieringTempDirectory => Path.Combine(_dataDirectory, ".tiering-tmp");

    public void SetColdHydrator(
        Func<string, string, CancellationToken, ValueTask<HydrateDbOutcome>>? hydrator,
        Func<DbHydrated, CancellationToken, ValueTask>? installed = null)
    {
        Volatile.Write(ref _hydrationInstalled, installed);
        Volatile.Write(ref _coldHydrator, hydrator);
    }

    public async ValueTask<EnsureLocalOutcome> EnsureLocalAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var path = DatabasePath(databaseKey);
        if (_hot.IsHot(databaseKey) || File.Exists(path))
        {
            return new DbAlreadyLocal(databaseKey);
        }

        if (Volatile.Read(ref _coldHydrator) is not { } hydrator)
        {
            return new DbNotInColdStore(databaseKey);
        }

        var hydrated = await HydrateLockedAsync(databaseKey, path, hydrator, cancellationToken).ConfigureAwait(false);
        return hydrated switch
        {
            DbHydrated done => await AdmitEnsuredAsync(done, cancellationToken).ConfigureAwait(false),
            DbNotInColdStore missing => missing,
            StorageFailure failure => failure,
        };
    }

    private async ValueTask<EnsureLocalOutcome> AdmitEnsuredAsync(DbHydrated hydrated, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenAndBootstrapLockedAsync(hydrated.DatabaseKey, cancellationToken, hydratedHint: true).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await DisposeEnsuredAsync(conn, hydrated).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<EnsureLocalOutcome> DisposeEnsuredAsync(SqliteConnection conn, DbHydrated hydrated)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return hydrated;
    }

    public bool IsLocalHot(string databaseKey) => _hot.IsHot(databaseKey);

    public IReadOnlyList<(string DatabaseKey, long LastAccessTimestamp, long DiskBytes)> ListHotDatabases()
    {
        var snapshot = _hot.Snapshot();
        var list = new List<(string DatabaseKey, long LastAccessTimestamp, long DiskBytes)>(snapshot.Count);
        for (var i = 0; i < snapshot.Count; i++)
        {
            list.Add((snapshot[i].DatabaseKey, snapshot[i].LastAccessTimestamp, snapshot[i].DiskBytes));
        }

        return list;
    }

    public long GetCachedRestoreEpoch(string databaseKey) => _hot.Peek(databaseKey)?.RestoreEpoch ?? 0;

    public async ValueTask<PeerCursorOutcome> GetRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (_hot.Peek(databaseKey) is { State: HotState.Hot } slot)
        {
            return slot.RestoreEpoch;
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return 0L;
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => 0L,
            SqliteConnection conn => await ReadEpochAndCloseAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        CancellationToken cancellationToken = default) =>
        EvictDatabaseAsync(databaseKey, upload, computeHash: true, cancellationToken);

    public async ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        bool computeHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var path = DatabasePath(databaseKey);
        if (!File.Exists(path))
        {
            return new EvictSkipped(databaseKey, "Database is not stored locally.");
        }

        if (!_hot.TryBeginEvict(databaseKey, out var slot))
        {
            return new EvictBusy(databaseKey, slot?.ActiveReaders ?? 0);
        }

        var evicted = false;
        try
        {
            var outcome = await EvictLockedAsync(databaseKey, path, upload, computeHash, cancellationToken).ConfigureAwait(false);
            evicted = outcome switch
            {
                DatabaseEvicted => true,
                EvictSkipped => false,
                EvictBusy => false,
                StorageFailure => false,
            };
            return outcome;
        }
        finally
        {
            if (!evicted && slot is not null)
            {
                _hot.CancelEvict(slot);
            }
        }
    }

    public async ValueTask<RestoreDatabaseOutcome> RestoreFromBackupAsync(
        string databaseKey,
        string sourcePath,
        long restoreEpoch,
        RestoreAdmission admission,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (admission.Kind == RestoreKind.OperatorRestore)
        {
            var snapshotEpoch = await ReadSnapshotEpochAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (snapshotEpoch == long.MaxValue)
            {
                return new StorageFailure("The backup restore epoch cannot be advanced.");
            }

            restoreEpoch = Math.Max(restoreEpoch, snapshotEpoch + 1);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new RestoreBusy(databaseKey, exclusive.ActiveReaders);
        }

        SqliteRestoreOutcome restored;
        var discarded = 0L;
        try
        {
            var targetPath = DatabasePath(databaseKey);
            var replaced = await ReadReplacedEpochAsync(targetPath, exclusive, cancellationToken).ConfigureAwait(false);
            if (replaced is not long currentEpoch)
            {
                return replaced switch
                {
                    StorageFailure failure => failure,
                    long => new StorageFailure("The epoch of the database being replaced could not be read."),
                };
            }

            if (restoreEpoch < currentEpoch || (restoreEpoch == currentEpoch && !admission.ReplacesSameEpoch))
            {
                return new RestoreSuperseded(databaseKey, restoreEpoch, currentEpoch);
            }

            if (admission.CountsDiscardedWrites)
            {
                discarded = await CountDiscardedWritesAsync(sourcePath, targetPath, cancellationToken).ConfigureAwait(false);
            }

            ForgetHot(databaseKey);
            if (EnsureParentDirectory(targetPath) is { } directoryFailure)
            {
                return new StorageFailure(directoryFailure.Detail);
            }

            restored = await SqliteAdapter.RestoreFromFileAsync(
                sourcePath,
                targetPath,
                cancellationToken,
                (conn, ct) => PrepareRestoredTargetAsync(conn, restoreEpoch, admission, ct),
                consumeSource: true).ConfigureAwait(false);
            if (restored is SqliteRestoreCompleted)
            {
                ForgetReplicationBacklog(databaseKey);
            }

            ForgetHot(databaseKey);
        }
        finally
        {
            EndExclusive(exclusive);
        }

        return restored switch
        {
            SqliteRestoreCompleted => await FinishRestoreAsync(databaseKey, restoreEpoch, discarded, CancellationToken.None).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<PeerCursorOutcome> ReadReplacedEpochAsync(string targetPath, ExclusiveSlot exclusive, CancellationToken cancellationToken)
    {
        if (exclusive.Slot is { } slot)
        {
            return slot.RestoreEpoch;
        }

        if (!File.Exists(targetPath))
        {
            return -1L;
        }

        return await ReadFileEpochAsync(targetPath, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<PeerCursorOutcome> ReadFileEpochAsync(string targetPath, CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(targetPath, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadEpochAndCloseAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<long> CountDiscardedWritesAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath))
        {
            return 0L;
        }

        var incoming = await SqliteAdapter.ScalarReadOnlyAsync(
            sourcePath,
            "SELECT value FROM _ts_meta WHERE key = @key LIMIT 1;",
            [("@key", RestoredHlcMetaKey)],
            cancellationToken).ConfigureAwait(false);
        var restoredHlc = incoming switch
        {
            SqliteScalarValue { Value: string text } when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hlc) => hlc,
            SqliteScalarValue => 0L,
            SqliteUniqueViolation => 0L,
            SqliteForeignKeyViolation => 0L,
            SqliteConstraintViolation => 0L,
            SqliteBusy => 0L,
            SqliteStorageFailure => 0L,
        };
        if (restoredHlc <= 0)
        {
            return 0L;
        }

        var opened = await SqliteAdapter.OpenDirectAsync(targetPath, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CountLocalOpsAfterAsync(conn, restoredHlc, cancellationToken).ConfigureAwait(false),
            SqliteBusy => 0L,
            SqliteStorageFailure => 0L,
        };
    }

    private async ValueTask<long> CountLocalOpsAfterAsync(SqliteConnection conn, long restoredHlc, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var counted = await SqliteAdapter.ScalarAsync(
                conn,
                null,
                "SELECT COUNT(*) FROM _ts_oplog WHERE origin_node = @node AND hlc > @hlc;",
                [("@node", NodeId), ("@hlc", restoredHlc)],
                cancellationToken).ConfigureAwait(false);
            return counted switch
            {
                SqliteScalarValue { Value: long count } => count,
                SqliteScalarValue => 0L,
                SqliteUniqueViolation => 0L,
                SqliteForeignKeyViolation => 0L,
                SqliteConstraintViolation => 0L,
                SqliteBusy => 0L,
                SqliteStorageFailure => 0L,
            };
        }
    }

    private void ForgetHot(string databaseKey)
    {
        if (_hot.Remove(databaseKey, HotState.Unknown) is { } slot)
        {
            SqliteAdapter.ClearPool(slot.Path);
        }
    }

    private static async ValueTask<long> ReadSnapshotEpochAsync(string sourcePath, CancellationToken cancellationToken)
    {
        var read = await SqliteAdapter.ScalarReadOnlyAsync(
            sourcePath,
            "SELECT value FROM _ts_meta WHERE key = @key LIMIT 1;",
            [("@key", RestoreEpochMetaKey)],
            cancellationToken).ConfigureAwait(false);
        return read switch
        {
            SqliteScalarValue { Value: string text } when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch) => epoch,
            SqliteScalarValue => 0L,
            SqliteUniqueViolation => 0L,
            SqliteForeignKeyViolation => 0L,
            SqliteConstraintViolation => 0L,
            SqliteBusy => 0L,
            SqliteStorageFailure => 0L,
        };
    }

    private async ValueTask<SqliteStorageFailure?> PrepareRestoredTargetAsync(SqliteConnection conn, long restoreEpoch, RestoreAdmission admission, CancellationToken cancellationToken)
    {
        if (await PrepareSnapshotSchemaAsync(conn, cancellationToken).ConfigureAwait(false) is { } failure)
        {
            return failure;
        }

        return await StampRestoreAsync(conn, restoreEpoch, admission, cancellationToken).ConfigureAwait(false) is { } stampFailure
            ? new SqliteStorageFailure(stampFailure.Detail)
            : null;
    }

    private async ValueTask<RestoreDatabaseOutcome> FinishRestoreAsync(string databaseKey, long restoreEpoch, long discarded, CancellationToken cancellationToken)
    {
        var announced = false;
        try
        {
            var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            RestoreDatabaseOutcome finished = openOutcome switch
            {
                SqliteConnection conn => await CompleteRestoreAsync(conn, databaseKey, discarded, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            announced = finished is DatabaseRestored;
            return finished;
        }
        finally
        {
            if (!announced)
            {
                RaiseDatabaseRestored(new DatabaseRestoredEvent(databaseKey, restoreEpoch, 0));
            }
        }
    }

    private async ValueTask<RestoreDatabaseOutcome> CompleteRestoreAsync(SqliteConnection conn, string databaseKey, long discarded, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var epoch = await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            if (epoch is not long effectiveEpoch)
            {
                return epoch switch
                {
                    StorageFailure failure => failure,
                    long => new StorageFailure("The restored database epoch could not be read."),
                };
            }

            var stats = await ReadOpLogStatsAsync(conn, null, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats opLog => CompleteRestore(databaseKey, effectiveEpoch, opLog, discarded),
                StorageFailure failure => failure,
            };
        }
    }

    private async ValueTask<StorageFailure?> StampRestoreAsync(SqliteConnection conn, long restoreEpoch, RestoreAdmission admission, CancellationToken cancellationToken)
    {
        var stats = await ReadOpLogStatsAsync(conn, null, cancellationToken).ConfigureAwait(false);
        if (stats is not OpLogStats opLog)
        {
            return stats switch
            {
                StorageFailure failure => failure,
                OpLogStats => new StorageFailure("The restored op log could not be read."),
            };
        }

        var fileEpoch = await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        if (fileEpoch is not long carriedEpoch)
        {
            return fileEpoch switch
            {
                StorageFailure failure => failure,
                long => new StorageFailure("The restored database epoch could not be read."),
            };
        }

        var operatorRestore = admission.Kind == RestoreKind.OperatorRestore;
        if (operatorRestore ? carriedEpoch >= restoreEpoch : carriedEpoch != restoreEpoch)
        {
            return new StorageFailure($"Snapshot epoch {carriedEpoch} is incompatible with restore epoch {restoreEpoch}.");
        }

        Clock.SeedFrom(opLog.MaxHlc);
        var stamps = new List<(string Name, object? Value)>
        {
            ("@epochKey", RestoreEpochMetaKey),
            ("@epoch", restoreEpoch.ToString(CultureInfo.InvariantCulture)),
            ("@originKey", RestoredByNodeMetaKey),
        };
        if (operatorRestore)
        {
            stamps.Add(("@restoredKey", RestoredHlcMetaKey));
            stamps.Add(("@restored", Clock.Next().ToString(CultureInfo.InvariantCulture)));
            stamps.Add(("@origin", NodeId));
        }

        await using var tx = conn.BeginTransaction();
        var stamped = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"""
            INSERT INTO _ts_meta (key, value) VALUES (@epochKey, @epoch) ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            {(operatorRestore ? RestoredHlcStampSql : string.Empty)}
            {(operatorRestore ? RestoredByNodeStampSql : RestoredByNodeForgetSql)}
            DELETE FROM _ts_peer_cursors;
            DELETE FROM _ts_deferred_ops;
            DELETE FROM _ts_dead_letters;
            """,
            stamps,
            cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(stamped) is { } stampFailure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return stampFailure;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        return null;
    }

    private DatabaseRestored CompleteRestore(string databaseKey, long restoreEpoch, OpLogStats stats, long discarded)
    {
        Clock.SeedFrom(stats.MaxHlc);
        RaiseDatabaseRestored(new DatabaseRestoredEvent(databaseKey, restoreEpoch, stats.LastSeq));
        return new DatabaseRestored(databaseKey, restoreEpoch, stats.LastSeq, stats.MaxHlc, discarded);
    }

    private static async ValueTask<PeerCursorOutcome> ReadEpochAndCloseAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<EvictDatabaseOutcome> EvictLockedAsync(
        string databaseKey,
        string path,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        bool computeHash,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(TieringTempDirectory, $"{SafeFileName(databaseKey)}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.evict");
        try
        {
            var exported = await ExportForEvictionAsync(databaseKey, path, tempPath, computeHash, cancellationToken).ConfigureAwait(false);
            return exported switch
            {
                SnapshotExportMeta meta => await UploadAndDropAsync(databaseKey, path, tempPath, meta, upload, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    private readonly union EvictionExportOutcome(SnapshotExportMeta, StorageFailure);

    private async ValueTask<EvictionExportOutcome> ExportForEvictionAsync(
        string databaseKey,
        string path,
        string tempPath,
        bool computeHash,
        CancellationToken cancellationToken)
    {
        SqliteAdapter.ClearPool(path);
        var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CheckpointAndExportAsync(conn, databaseKey, tempPath, computeHash, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<EvictionExportOutcome> CheckpointAndExportAsync(
        SqliteConnection conn,
        string databaseKey,
        string tempPath,
        bool computeHash,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var epochRead = await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            var restoredRead = await ReadMetaLongAsync(conn, null, RestoredHlcMetaKey, cancellationToken).ConfigureAwait(false);
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            var restored = restoredRead switch
            {
                long value => value,
                StorageFailure => 0L,
            };
            if (restoredRead is StorageFailure restoredFailure)
            {
                return restoredFailure;
            }

            return stats switch
            {
                OpLogStats s => epochRead switch
                {
                    long epoch => await BackupForEvictionAsync(
                        conn,
                        databaseKey,
                        tempPath,
                        s with { MaxHlc = Math.Max(s.MaxHlc, restored) },
                        epoch,
                        computeHash,
                        cancellationToken).ConfigureAwait(false),
                    StorageFailure f => f,
                },
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<EvictionExportOutcome> BackupForEvictionAsync(
        SqliteConnection conn,
        string databaseKey,
        string tempPath,
        OpLogStats stats,
        long epoch,
        bool computeHash,
        CancellationToken cancellationToken)
    {
        var backup = await SqliteAdapter.BackupSteppedAsync(conn, tempPath, timeProvider, durable: false, cancellationToken).ConfigureAwait(false);
        return backup switch
        {
            SqliteBackupCompleted done => new SnapshotExportMeta(
                databaseKey,
                done.SizeBytes,
                stats.LastSeq,
                stats.MaxHlc,
                epoch,
                computeHash ? await HashFileAsync(done.FilePath, cancellationToken).ConfigureAwait(false) : string.Empty),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<EvictDatabaseOutcome> UploadAndDropAsync(
        string databaseKey,
        string path,
        string tempPath,
        SnapshotExportMeta meta,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        CancellationToken cancellationToken)
    {
        var uploaded = await upload(tempPath, meta, cancellationToken).ConfigureAwait(false);
        return uploaded switch
        {
            EvictUploadVerified verified => DropAfterUpload(databaseKey, path, verified, meta),
            StorageFailure f => f,
        };
    }

    private DatabaseEvicted DropAfterUpload(string databaseKey, string path, EvictUploadVerified verified, SnapshotExportMeta meta)
    {
        _hot.Remove(databaseKey, HotState.Cold);
        DeleteDatabaseFileSet(path);
        return new DatabaseEvicted(databaseKey, verified.ObjectKey, meta.SizeBytes, meta.LastSeq, meta.MaxHlc);
    }

    private async ValueTask<HydrateDbOutcome> HydrateLockedAsync(
        string databaseKey,
        string path,
        Func<string, string, CancellationToken, ValueTask<HydrateDbOutcome>> hydrator,
        CancellationToken cancellationToken)
    {
        var targetDir = Path.GetDirectoryName(path) ?? TieringTempDirectory;
        var tempPath = Path.Combine(targetDir, $"{SafeFileName(databaseKey)}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.hydrate.tmp");
        try
        {
            if (EnsureParentDirectory(tempPath) is { } tempFailure)
            {
                return new StorageFailure(tempFailure.Detail);
            }

            var fetched = await hydrator(databaseKey, tempPath, cancellationToken).ConfigureAwait(false);
            return fetched switch
            {
                DbHydrated hydrated => RequestDrainAfterHydrate(databaseKey, await InstallAndNotifyAsync(path, tempPath, hydrated, cancellationToken).ConfigureAwait(false)),
                DbNotInColdStore missing => missing,
                StorageFailure f => f,
            };
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    private async ValueTask<HydrateDbOutcome> InstallAndNotifyAsync(string path, string tempPath, DbHydrated hydrated, CancellationToken cancellationToken)
    {
        var installed = await InstallHydratedAsync(path, tempPath, hydrated, cancellationToken).ConfigureAwait(false);
        var succeeded = installed switch
        {
            DbHydrated => true,
            DbNotInColdStore => false,
            StorageFailure => false,
        };
        if (succeeded && Volatile.Read(ref _hydrationInstalled) is { } notify)
        {
            await notify(hydrated, CancellationToken.None).ConfigureAwait(false);
        }

        return installed;
    }

    private static async ValueTask<HydrateDbOutcome> InstallHydratedAsync(string path, string tempPath, DbHydrated hydrated, CancellationToken cancellationToken)
    {
        if (EnsureParentDirectory(path) is { } directoryFailure)
        {
            return new StorageFailure(directoryFailure.Detail);
        }

        var installed = await SqliteAdapter.RestoreFromFileAsync(
            tempPath,
            path,
            cancellationToken,
            hydrated.RestoreEpoch is long expected ? (conn, ct) => VerifyHydratedEpochAsync(conn, expected, ct) : PrepareSnapshotSchemaAsync,
            consumeSource: true).ConfigureAwait(false);
        return installed switch
        {
            SqliteRestoreCompleted => hydrated,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<SqliteStorageFailure?> VerifyHydratedEpochAsync(SqliteConnection conn, long expected, CancellationToken cancellationToken)
    {
        if (await PrepareSnapshotSchemaAsync(conn, cancellationToken).ConfigureAwait(false) is { } schemaFailure)
        {
            return schemaFailure;
        }

        var read = await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        return read switch
        {
            long epoch when epoch == expected => null,
            long epoch => new SqliteStorageFailure($"Cold snapshot restore epoch {epoch} does not match manifest epoch {expected}."),
            StorageFailure failure => new SqliteStorageFailure(failure.Detail),
        };
    }

    private static async ValueTask<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

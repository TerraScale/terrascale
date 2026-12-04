using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DbHydrated(string DatabaseKey, long SizeBytes);

public readonly record struct DbNotInColdStore(string DatabaseKey);

public readonly union HydrateDbOutcome(DbHydrated, DbNotInColdStore, StorageFailure);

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

public readonly record struct DatabaseRestored(string DatabaseKey, long RestoreEpoch, long LastSeq, long MaxHlc);

public readonly record struct RestoreBusy(string DatabaseKey, int ActiveReaders);

public readonly union RestoreDatabaseOutcome(DatabaseRestored, RestoreBusy, StorageFailure);

public sealed partial class DocumentEngine
{
    private Func<string, string, CancellationToken, ValueTask<HydrateDbOutcome>>? _coldHydrator;

    private string TieringTempDirectory => Path.Combine(_dataDirectory, ".tiering-tmp");

    public void SetColdHydrator(Func<string, string, CancellationToken, ValueTask<HydrateDbOutcome>>? hydrator) =>
        Volatile.Write(ref _coldHydrator, hydrator);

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

        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return 0L;
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await ReadEpochAndCloseAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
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

        var outcome = await EvictLockedAsync(databaseKey, path, upload, cancellationToken).ConfigureAwait(false);
        if (slot is not null && outcome is not DatabaseEvicted)
        {
            _hot.CancelEvict(slot);
        }

        return outcome;
    }

    public async ValueTask<RestoreDatabaseOutcome> RestoreFromBackupAsync(
        string databaseKey,
        string sourcePath,
        long restoreEpoch,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!_hot.TryBeginEvict(databaseKey, out var slot))
        {
            return new RestoreBusy(databaseKey, slot?.ActiveReaders ?? 0);
        }

        var targetPath = DatabasePath(databaseKey);
        ForgetHot(databaseKey);
        if (EnsureParentDirectory(targetPath) is { } directoryFailure)
        {
            return new StorageFailure(directoryFailure.Detail);
        }

        var restored = await SqliteAdapter.RestoreFromFileAsync(sourcePath, targetPath, cancellationToken).ConfigureAwait(false);
        return restored switch
        {
            SqliteRestoreCompleted => await FinishRestoreAsync(databaseKey, restoreEpoch, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private void ForgetHot(string databaseKey)
    {
        if (_hot.Remove(databaseKey, HotState.Unknown) is { } slot)
        {
            SqliteAdapter.ClearPool(slot.Path);
        }
    }

    private async ValueTask<RestoreDatabaseOutcome> FinishRestoreAsync(string databaseKey, long restoreEpoch, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await StampRestoreAsync(conn, databaseKey, restoreEpoch, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<RestoreDatabaseOutcome> StampRestoreAsync(SqliteConnection conn, string databaseKey, long restoreEpoch, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var stamped = await WriteMetaAsync(conn, RestoreEpochMetaKey, restoreEpoch.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(stamped) is { } stampFailure)
            {
                return stampFailure;
            }

            var cleared = await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                "DELETE FROM _ts_peer_cursors WHERE peer_node = @self;",
                [("@self", nodeId)],
                cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(cleared) is { } clearFailure)
            {
                return clearFailure;
            }

            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => CompleteRestore(databaseKey, restoreEpoch, s),
                StorageFailure f => f,
            };
        }
    }

    private DatabaseRestored CompleteRestore(string databaseKey, long restoreEpoch, OpLogStats stats)
    {
        _hot.Peek(databaseKey)?.SetRestoreEpoch(restoreEpoch);
        Clock.SeedFrom(stats.MaxHlc);
        return new DatabaseRestored(databaseKey, restoreEpoch, stats.LastSeq, stats.MaxHlc);
    }

    private static async ValueTask<PeerCursorOutcome> ReadEpochAndCloseAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadMetaLongAsync(conn, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<EvictDatabaseOutcome> EvictLockedAsync(
        string databaseKey,
        string path,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(TieringTempDirectory, $"{SafeFileName(databaseKey)}.{Ulid.NewUlid()}.evict");
        try
        {
            var exported = await ExportForEvictionAsync(databaseKey, path, tempPath, cancellationToken).ConfigureAwait(false);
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

    private static async ValueTask<EvictionExportOutcome> ExportForEvictionAsync(string databaseKey, string path, string tempPath, CancellationToken cancellationToken)
    {
        SqliteAdapter.ClearPool(path);
        var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CheckpointAndExportAsync(conn, databaseKey, tempPath, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<EvictionExportOutcome> CheckpointAndExportAsync(SqliteConnection conn, string databaseKey, string tempPath, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var checkpoint = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "PRAGMA wal_checkpoint(TRUNCATE);",
                [],
                static reader => reader.GetInt64(0),
                cancellationToken).ConfigureAwait(false);
            var checkpointFailure = checkpoint switch
            {
                IReadOnlyList<long> rows when rows.Count > 0 && rows[0] != 0 => (StorageFailure?)new StorageFailure("WAL checkpoint could not complete; database is busy."),
                IReadOnlyList<long> => null,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            if (checkpointFailure is { } failed)
            {
                return failed;
            }

            var epoch = await ReadMetaLongAsync(conn, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => await BackupForEvictionAsync(conn, databaseKey, tempPath, s, epoch, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<EvictionExportOutcome> BackupForEvictionAsync(
        SqliteConnection conn,
        string databaseKey,
        string tempPath,
        OpLogStats stats,
        long epoch,
        CancellationToken cancellationToken)
    {
        var backup = await SqliteAdapter.BackupToFileAsync(conn, tempPath, cancellationToken).ConfigureAwait(false);
        return backup switch
        {
            SqliteBackupCompleted done => new SnapshotExportMeta(
                databaseKey,
                done.SizeBytes,
                stats.LastSeq,
                stats.MaxHlc,
                epoch,
                await HashFileAsync(done.FilePath, cancellationToken).ConfigureAwait(false)),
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
        var tempPath = Path.Combine(TieringTempDirectory, $"{SafeFileName(databaseKey)}.{Ulid.NewUlid()}.hydrate");
        try
        {
            if (EnsureParentDirectory(tempPath) is { } tempFailure)
            {
                return new StorageFailure(tempFailure.Detail);
            }

            var fetched = await hydrator(databaseKey, tempPath, cancellationToken).ConfigureAwait(false);
            return fetched switch
            {
                DbHydrated hydrated => await InstallHydratedAsync(path, tempPath, hydrated, cancellationToken).ConfigureAwait(false),
                DbNotInColdStore missing => missing,
                StorageFailure f => f,
            };
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    private static async ValueTask<HydrateDbOutcome> InstallHydratedAsync(string path, string tempPath, DbHydrated hydrated, CancellationToken cancellationToken)
    {
        if (EnsureParentDirectory(path) is { } directoryFailure)
        {
            return new StorageFailure(directoryFailure.Detail);
        }

        var installed = await SqliteAdapter.RestoreFromFileAsync(tempPath, path, cancellationToken).ConfigureAwait(false);
        return installed switch
        {
            SqliteRestoreCompleted => hydrated,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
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

using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct EvictReuseMiss;

public readonly union EvictReuseOutcome(EvictUploadVerified, EvictReuseMiss, StorageFailure);

public sealed partial class DocumentEngine
{
    private static ReadOnlySpan<byte> SqliteHeaderMagicBytes => "SQLite format 3\0"u8;

    [GeneratedRegex(@"^(?:[0-9A-Z]{26}\.[0-9A-Z]{26}\.restore\.sqlite|.+\.[0-9A-Z]{26}\.hydrate\.tmp|.+\.restore-[0-9a-fA-F]{32}\.tmp)(?:\.[0-9A-Z]{26}\.tmp)?(?:-journal|-wal|-shm)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StagingFileName();

    public void SweepTieringTempFiles()
    {
        try
        {
            if (Directory.Exists(TieringTempDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(TieringTempDirectory))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".evict", StringComparison.Ordinal)
                        || name.EndsWith(".tmp", StringComparison.Ordinal)
                        || name.EndsWith("-journal", StringComparison.Ordinal))
                    {
                        DeleteQuietly(file);
                    }
                }
            }

            if (Directory.Exists(_dbsDirectory))
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(_dbsDirectory, "*.*.*", options))
                {
                    if (StagingFileName().IsMatch(Path.GetFileName(file)))
                    {
                        DeleteQuietly(file);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        CancellationToken cancellationToken = default) =>
        EvictDatabaseAsync(databaseKey, upload, computeHash: true, tryReuseCold: null, cancellationToken);

    public ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        bool computeHash,
        CancellationToken cancellationToken = default) =>
        EvictDatabaseAsync(databaseKey, upload, computeHash, tryReuseCold: null, cancellationToken);

    public async ValueTask<EvictDatabaseOutcome> EvictDatabaseAsync(
        string databaseKey,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        bool computeHash,
        Func<SnapshotExportMeta, CancellationToken, ValueTask<EvictReuseOutcome>>? tryReuseCold,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (IsPlatformDatabaseKey(databaseKey))
        {
            return new EvictSkipped(databaseKey, "Platform databases always stay on local storage.");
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
        var journalModeChanged = false;
        try
        {
            var outcome = await EvictLockedAsync(
                databaseKey,
                path,
                slot?.CleanHydrated,
                upload,
                computeHash,
                tryReuseCold,
                () => journalModeChanged = true,
                cancellationToken).ConfigureAwait(false);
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
                if (journalModeChanged)
                {
                    _hot.Remove(databaseKey, HotState.Unknown);
                }
                else
                {
                    _hot.CancelEvict(slot);
                }
            }
        }
    }

    private readonly record struct PreparedEvictionFile(string SourcePath, SnapshotExportMeta Meta);

    private readonly union EvictionExportOutcome(PreparedEvictionFile, StorageFailure);

    private readonly record struct EvictionMetaValues(OpLogStats Stats, long RestoreEpoch);

    private readonly union EvictionMetaOutcome(EvictionMetaValues, StorageFailure);

    private async ValueTask<EvictDatabaseOutcome> EvictLockedAsync(
        string databaseKey,
        string path,
        CleanHydratedBaseline? cleanBaseline,
        Func<string, SnapshotExportMeta, CancellationToken, ValueTask<EvictUploadOutcome>> upload,
        bool computeHash,
        Func<SnapshotExportMeta, CancellationToken, ValueTask<EvictReuseOutcome>>? tryReuseCold,
        Action markJournalModeChanged,
        CancellationToken cancellationToken)
    {
        SqliteAdapter.ClearPool(path);
        if (tryReuseCold is not null && cleanBaseline is not null && MatchesCleanBaseline(path, cleanBaseline))
        {
            var metaOutcome = await ReadEvictionMetaReadOnlyAsync(path, cancellationToken).ConfigureAwait(false);
            if (metaOutcome is EvictionMetaValues values)
            {
                var reuseMeta = new SnapshotExportMeta(
                    databaseKey,
                    cleanBaseline.FileLength,
                    values.Stats.LastSeq,
                    values.Stats.MaxHlc,
                    values.RestoreEpoch,
                    string.Empty);
                var reused = await tryReuseCold(reuseMeta, cancellationToken).ConfigureAwait(false);
                switch (reused)
                {
                    case EvictUploadVerified verified:
                        return DropAfterUpload(databaseKey, path, verified, reuseMeta);
                    case EvictReuseMiss:
                        break;
                    case StorageFailure failure:
                        return failure;
                }
            }
        }

        var tempPath = Path.Combine(TieringTempDirectory, $"{SafeFileName(databaseKey)}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.evict");
        try
        {
            var exported = await ExportForEvictionAsync(
                databaseKey,
                path,
                tempPath,
                computeHash,
                markJournalModeChanged,
                cancellationToken).ConfigureAwait(false);
            return exported switch
            {
                PreparedEvictionFile prepared => await UploadAndDropAsync(
                    databaseKey,
                    path,
                    prepared.SourcePath,
                    prepared.Meta,
                    upload,
                    cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    private static async ValueTask<EvictionMetaOutcome> ReadEvictionMetaReadOnlyAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await ReadEvictionMetaAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return new StorageFailure(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new StorageFailure(ex.Message);
        }
    }

    private static async ValueTask<EvictionMetaOutcome> ReadEvictionMetaAsync(SqliteConnection conn, CancellationToken cancellationToken)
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
                long epoch => new EvictionMetaValues(s with { MaxHlc = Math.Max(s.MaxHlc, restored) }, epoch),
                StorageFailure f => f,
            },
            StorageFailure f => f,
        };
    }

    private async ValueTask<EvictionExportOutcome> ExportForEvictionAsync(
        string databaseKey,
        string path,
        string tempPath,
        bool computeHash,
        Action markJournalModeChanged,
        CancellationToken cancellationToken)
    {
        SqliteAdapter.ClearPool(path);
        var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CheckpointAndExportAsync(conn, databaseKey, path, tempPath, computeHash, markJournalModeChanged, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<EvictionExportOutcome> CheckpointAndExportAsync(
        SqliteConnection conn,
        string databaseKey,
        string path,
        string tempPath,
        bool computeHash,
        Action markJournalModeChanged,
        CancellationToken cancellationToken)
    {
        EvictionMetaValues values = default;
        var directReady = false;
        await using (conn)
        {
            var metaOutcome = await ReadEvictionMetaAsync(conn, cancellationToken).ConfigureAwait(false);
            switch (metaOutcome)
            {
                case EvictionMetaValues found:
                    values = found;
                    break;
                case StorageFailure failure:
                    return failure;
            }

            var checkpoint = await SqliteAdapter.CheckpointAsync(conn, truncate: true, cancellationToken).ConfigureAwait(false);
            if (checkpoint is SqliteCheckpointed { Complete: true })
            {
                var switched = await TrySwitchToDeleteJournalAsync(conn, cancellationToken).ConfigureAwait(false);
                if (switched)
                {
                    markJournalModeChanged();
                    directReady = true;
                }
            }

            if (!directReady)
            {
                return await BackupForEvictionAsync(conn, databaseKey, tempPath, values.Stats, values.RestoreEpoch, computeHash, cancellationToken).ConfigureAwait(false);
            }
        }

        SqliteAdapter.ClearPool(path);
        if (!HasNonEmptyWal(path) && File.Exists(path))
        {
            var sizeBytes = new FileInfo(path).Length;
            var hash = computeHash ? await HashFileAsync(path, cancellationToken).ConfigureAwait(false) : string.Empty;
            var meta = new SnapshotExportMeta(databaseKey, sizeBytes, values.Stats.LastSeq, values.Stats.MaxHlc, values.RestoreEpoch, hash);
            return new PreparedEvictionFile(path, meta);
        }

        var reopened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
        return reopened switch
        {
            SqliteConnection fallbackConn => await RunFallbackBackupAsync(fallbackConn, databaseKey, tempPath, values.Stats, values.RestoreEpoch, computeHash, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<EvictionExportOutcome> RunFallbackBackupAsync(
        SqliteConnection conn,
        string databaseKey,
        string tempPath,
        OpLogStats stats,
        long epoch,
        bool computeHash,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await BackupForEvictionAsync(conn, databaseKey, tempPath, stats, epoch, computeHash, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<bool> TrySwitchToDeleteJournalAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = DELETE;";
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is string mode && string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return false;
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
            SqliteBackupCompleted done => new PreparedEvictionFile(
                done.FilePath,
                new SnapshotExportMeta(
                    databaseKey,
                    done.SizeBytes,
                    stats.LastSeq,
                    stats.MaxHlc,
                    epoch,
                    computeHash ? await HashFileAsync(done.FilePath, cancellationToken).ConfigureAwait(false) : string.Empty)),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static CleanHydratedBaseline? CaptureCleanHydratedBaseline(PendingAdmission admission)
    {
        if (!admission.Hydrated || admission.HydratedBeforeBootstrap is not { } before || HasNonEmptyWal(admission.Path))
        {
            return null;
        }

        var after = TryReadSqliteHeaderStamp(admission.Path);
        if (after is null
            || after.SchemaCookie != before.SchemaCookie
            || after.FileLength != before.FileLength
            || (after.ChangeCounter != before.ChangeCounter && after.ChangeCounter != before.ChangeCounter + 1))
        {
            return null;
        }

        return after;
    }

    private static bool MatchesCleanBaseline(string path, CleanHydratedBaseline baseline)
    {
        if (HasNonEmptyWal(path))
        {
            return false;
        }

        var current = TryReadSqliteHeaderStamp(path);
        return current is not null
            && current.ChangeCounter == baseline.ChangeCounter
            && current.SchemaCookie == baseline.SchemaCookie
            && current.FileLength == baseline.FileLength;
    }

    private static CleanHydratedBaseline? TryReadSqliteHeaderStamp(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.None);
            var length = RandomAccess.GetLength(handle);
            if (length < 48)
            {
                return null;
            }

            Span<byte> header = stackalloc byte[48];
            var read = RandomAccess.Read(handle, header, 0);
            if (read < 48 || !header[..16].SequenceEqual(SqliteHeaderMagicBytes))
            {
                return null;
            }

            var changeCounter = BinaryPrimitives.ReadUInt32BigEndian(header[24..28]);
            var schemaCookie = BinaryPrimitives.ReadUInt32BigEndian(header[40..44]);
            return new CleanHydratedBaseline(changeCounter, schemaCookie, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool HasNonEmptyWal(string path)
    {
        try
        {
            var wal = new FileInfo($"{path}-wal");
            return wal.Exists && wal.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}

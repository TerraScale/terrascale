using System.Buffers.Binary;
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct WalCheckpointFailure(string DatabaseKey, string Detail);

public readonly record struct WalCheckpointReport(
    int Checked,
    int Busy,
    int Failed,
    long WalBytesBefore,
    long WalBytesAfter,
    int Total,
    IReadOnlyList<WalCheckpointFailure> Failures);

public readonly record struct EngineDiagnostics(int OpenDatabases, long TotalDatabaseBytes, long TotalWalBytes);

public readonly record struct LegacyAutoVacuumMigration(
    string DatabaseKey,
    long BytesBefore,
    long BytesAfter)
{
    public long ReclaimedBytes => Math.Max(0, BytesBefore - BytesAfter);
}

public readonly record struct DatabaseIntegrityOk(string DatabaseKey);

public readonly record struct DatabaseIntegrityCorrupt(string DatabaseKey, string Detail);

public readonly record struct DatabaseIntegrityMissing(string DatabaseKey);

public readonly union IntegrityCheckOutcome(
    DatabaseIntegrityOk,
    DatabaseIntegrityCorrupt,
    DatabaseIntegrityMissing,
    StorageFailure);

public sealed partial class DocumentEngine
{
    private const long PassiveCheckpointWriteQuietMs = 2_000;
    private const long PassiveCheckpointForceWalBytes = 64L * 1024 * 1024;
    private const long BoundedTruncateQuietWalBytes = 2L * 1024 * 1024;
    private const long BoundedTruncateHardWalBytes = 192L * 1024 * 1024;
    private const long CutWithoutLimitWalBytes = 2 * BoundedTruncateHardWalBytes;
    private const long LegacyVacuumMinFreelistPages = 4_096;
    private const long LegacyVacuumMinFileBytes = LegacyVacuumMinFreelistPages * 1_024;
    private const long LegacyVacuumMaxFileBytes = 768L * 1024 * 1024;
    private const long LegacyVacuumMaxTotalFileBytes = 4L * 1024 * 1024 * 1024;
    private const long LegacyVacuumFreeSpaceHeadroomBytes = 256L * 1024 * 1024;
    private const int LegacyVacuumBusyTimeoutMs = 2_000;
    private const int LegacyVacuumCheckpointBusyTimeoutMs = 1_000;
    private const string LegacyAutoVacuumMigrationSql = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
    private const string DisableMmapPragma = "PRAGMA mmap_size = 0;";
    private static ReadOnlySpan<byte> SqliteHeaderMagic => "SQLite format 3\0"u8;
    private static readonly TimeSpan CutLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxCutLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LegacyVacuumCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LegacyVacuumGateTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LegacyVacuumBusyRetryBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LegacyVacuumSmallFreelistBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LegacyVacuumNonLegacyBackoff = TimeSpan.FromMinutes(30);
    private readonly Lock _legacyVacuumLock = new();
    private readonly ConcurrentDictionary<string, LegacyVacuumBackoff> _legacyVacuumBackoffs = new(StringComparer.Ordinal);
    private bool _hasLegacyVacuumCooldown;
    private long _lastLegacyVacuumTimestamp;
    private int _legacyVacuumInProgress;

    private readonly record struct LegacyVacuumBackoff(long CheckedTimestamp, TimeSpan Duration);

    private enum LegacyVacuumHeaderCheck
    {
        Candidate,
        SkipNonLegacy,
        SkipSmallFreelist,
    }

    public async ValueTask<IntegrityCheckOutcome> CheckIntegrityAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        var path = DatabasePath(databaseKey);
        if (!File.Exists(path))
        {
            return new DatabaseIntegrityMissing(databaseKey);
        }

        if (TakeCleanStop(path) is { } checkedAt)
        {
            _integrityCheckedAt[path] = checkedAt;
            return new DatabaseIntegrityOk(databaseKey);
        }

        var outcome = await SqliteAdapter.QuickCheckAsync(path, cancellationToken).ConfigureAwait(false);
        if (outcome is SqliteIntegrityOk)
        {
            _integrityCheckedAt[path] = timeProvider.GetUtcNow();
        }

        return outcome switch
        {
            SqliteIntegrityOk => new DatabaseIntegrityOk(databaseKey),
            SqliteIntegrityCorrupt corrupt => new DatabaseIntegrityCorrupt(databaseKey, corrupt.Detail),
            SqliteBusy busy => new StorageFailure(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    public async ValueTask<WalCheckpointReport> CheckpointAllOpenDatabasesAsync(bool truncate, CancellationToken cancellationToken)
    {
        var hot = _hot.Snapshot();
        var total = 0;
        var @checked = 0;
        var busy = 0;
        var failed = 0;
        long walBytesBefore = 0;
        long walBytesAfter = 0;
        List<WalCheckpointFailure>? failures = null;
        var checkpointedAny = false;
        for (var i = 0; i < hot.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            var databaseKey = hot[i].DatabaseKey;
            if (!truncate
                && _hot.Peek(databaseKey) is { } peeked
                && (peeked.State != HotState.Hot
                    || !File.Exists(peeked.Path)
                    || ShouldDeferPassiveCheckpoint(peeked, FileLength($"{peeked.Path}-wal"), Environment.TickCount64)))
            {
                continue;
            }

            if (!truncate && checkpointedAny)
            {
                await Task.Yield();
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }

            if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
            {
                continue;
            }

            if (slot.State != HotState.Hot || !File.Exists(slot.Path))
            {
                slot.ExitReader();
                continue;
            }

            var walPath = $"{slot.Path}-wal";
            var before = FileLength(walPath);
            var nowTick = Environment.TickCount64;
            if (!truncate && ShouldDeferPassiveCheckpoint(slot, before, nowTick))
            {
                slot.ExitReader();
                continue;
            }

            var boundedTruncate = !truncate && ShouldBoundedTruncate(slot, before, nowTick);
            var isQuiet = IsQuietForMaintenance(slot, nowTick);
            var tryIncrementalVacuum = !truncate && !boundedTruncate && isQuiet;
            checkpointedAny = true;
            var outcome = (truncate ? null : CheckpointOnKeptConnection(slot, tryIncrementalVacuum))
                ?? await CheckpointOnOpenedConnectionAsync(slot, truncate, tryIncrementalVacuum, cancellationToken).ConfigureAwait(false);
            if (boundedTruncate)
            {
                outcome = await CutWhileWritersWaitAsync(databaseKey, before, outcome, cancellationToken).ConfigureAwait(false);
            }

            if (outcome is SqliteStorageFailure && (slot.State != HotState.Hot || !File.Exists(slot.Path)))
            {
                continue;
            }

            var after = FileLength(walPath);
            slot.SetDiskBytes(FileLength(slot.Path) + after);
            total++;
            walBytesBefore += before;
            walBytesAfter += after;
            switch (outcome)
            {
                case SqliteCheckpointed done:
                    @checked++;
                    if (!done.Complete)
                    {
                        busy++;
                    }
                    break;
                case SqliteBusy:
                    busy++;
                    break;
                case SqliteStorageFailure failure:
                    failed++;
                    (failures ??= []).Add(new WalCheckpointFailure(databaseKey, failure.Detail));
                    break;
            }
        }

        return new WalCheckpointReport(
            @checked,
            busy,
            failed,
            walBytesBefore,
            walBytesAfter,
            total,
            failures is null ? [] : failures);
    }

    public async ValueTask<LegacyAutoVacuumMigration?> TryMigrateLegacyAutoVacuumAsync(CancellationToken cancellationToken)
    {
        var nowTimestamp = timeProvider.GetTimestamp();
        if (IsLegacyVacuumRateLimited(nowTimestamp)
            || Interlocked.CompareExchange(ref _legacyVacuumInProgress, 1, 0) != 0)
        {
            return null;
        }

        try
        {
            var hot = _hot.Snapshot();
            if (_legacyVacuumBackoffs.Count > Math.Max(hot.Count * 2, 256))
            {
                PruneLegacyVacuumBackoffs(hot);
            }

            var nowTick = Environment.TickCount64;
            for (var i = 0; i < hot.Count && !cancellationToken.IsCancellationRequested; i++)
            {
                var databaseKey = hot[i].DatabaseKey;
                if (IsLegacyVacuumBackedOff(databaseKey, nowTimestamp)
                    || _hot.Peek(databaseKey) is not { } peeked
                    || peeked.State != HotState.Hot
                    || !File.Exists(peeked.Path)
                    || !IsQuietForMaintenance(peeked, nowTick))
                {
                    continue;
                }

                var fileBytes = FileLength(peeked.Path);
                if (fileBytes is < LegacyVacuumMinFileBytes or > LegacyVacuumMaxTotalFileBytes)
                {
                    continue;
                }

                var walBytes = FileLength($"{peeked.Path}-wal");
                var headerCheck = ProbeLegacyVacuumHeader(peeked.Path, fileBytes, walBytes, out var liveBytes);
                if (headerCheck == LegacyVacuumHeaderCheck.SkipNonLegacy)
                {
                    RecordLegacyVacuumBackoff(databaseKey, nowTimestamp, LegacyVacuumNonLegacyBackoff);
                    continue;
                }

                if (headerCheck == LegacyVacuumHeaderCheck.SkipSmallFreelist)
                {
                    RecordLegacyVacuumBackoff(databaseKey, nowTimestamp, LegacyVacuumSmallFreelistBackoff);
                    continue;
                }

                if (liveBytes > LegacyVacuumMaxFileBytes)
                {
                    continue;
                }

                if (!HasEnoughFreeSpaceForLegacyVacuum(peeked.Path, liveBytes, walBytes))
                {
                    RecordLegacyVacuumBackoff(databaseKey, nowTimestamp, LegacyVacuumBusyRetryBackoff);
                    continue;
                }

                var migrated = await TryMigrateLegacyAutoVacuumDatabaseAsync(databaseKey, nowTimestamp, cancellationToken).ConfigureAwait(false);
                if (migrated is not null)
                {
                    return migrated;
                }
            }

            return null;
        }
        finally
        {
            Volatile.Write(ref _legacyVacuumInProgress, 0);
        }
    }

    public EngineDiagnostics GetEngineDiagnostics()
    {
        var paths = _hot.SnapshotPaths();
        long databaseBytes = 0;
        long walBytes = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            databaseBytes += FileLength(paths[i]);
            walBytes += FileLength($"{paths[i]}-wal");
        }

        return new EngineDiagnostics(paths.Count, databaseBytes, walBytes);
    }

    private static bool ShouldDeferPassiveCheckpoint(DbLeaseSlot slot, long walBytes, long nowTick)
    {
        if (walBytes <= 0)
        {
            return true;
        }

        if (walBytes >= PassiveCheckpointForceWalBytes)
        {
            return false;
        }

        var lastWriteTick = slot.LastWriteTick;
        return lastWriteTick != 0 && (nowTick - lastWriteTick) < PassiveCheckpointWriteQuietMs;
    }

    private static bool ShouldBoundedTruncate(DbLeaseSlot slot, long walBytes, long nowTick)
    {
        if (walBytes >= BoundedTruncateHardWalBytes)
        {
            return true;
        }

        if (walBytes < BoundedTruncateQuietWalBytes)
        {
            return false;
        }

        var lastWriteTick = slot.LastWriteTick;
        return lastWriteTick == 0 || (nowTick - lastWriteTick) >= PassiveCheckpointWriteQuietMs;
    }

    private async ValueTask<SqliteCheckpointOutcome> CutWhileWritersWaitAsync(
        string databaseKey,
        long walBytes,
        SqliteCheckpointOutcome copied,
        CancellationToken cancellationToken)
    {
        await using var gate = (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
        {
            return copied;
        }

        if (slot.State != HotState.Hot || !File.Exists(slot.Path))
        {
            slot.ExitReader();
            return copied;
        }

        var opened = await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CutAsync(conn, walBytes, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure when slot.State != HotState.Hot || !File.Exists(slot.Path) => copied,
            SqliteStorageFailure failure => failure,
        };
    }

    private async ValueTask<SqliteCheckpointOutcome> CutAsync(SqliteConnection conn, long walBytes, CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            using var limit = new CancellationTokenSource(walBytes >= CutWithoutLimitWalBytes ? MaxCutLimit : CutLimit, timeProvider);
            using var stop = limit.Token.Register(() => raw.sqlite3_interrupt(conn.Handle));
            var outcome = await SqliteAdapter.CheckpointBoundedTruncateAsync(conn, cancellationToken).ConfigureAwait(false);
            return outcome is SqliteStorageFailure && limit.IsCancellationRequested
                ? new SqliteBusy("The cut of the write-ahead log took too long and is tried again.")
                : outcome;
        }
    }

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointOnOpenedConnectionAsync(
        DbLeaseSlot slot,
        bool truncate,
        bool tryIncrementalVacuum,
        CancellationToken cancellationToken) =>
        await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => await CheckpointConnectionAsync(conn, truncate, tryIncrementalVacuum, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure failure => failure,
        };

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointConnectionAsync(
        SqliteConnection conn,
        bool truncate,
        bool tryIncrementalVacuum,
        CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            var outcome = await SqliteAdapter.CheckpointAsync(conn, truncate, cancellationToken).ConfigureAwait(false);
            if (tryIncrementalVacuum
                && outcome is SqliteCheckpointed { Complete: true }
                && conn.State == System.Data.ConnectionState.Open
                && conn.Handle is { IsInvalid: false, IsClosed: false } handle)
            {
                TryIncrementalVacuumRaw(handle);
            }

            return outcome;
        }
    }

    private static bool IsQuietForMaintenance(DbLeaseSlot slot, long nowTick) =>
        !slot.IsGroupLeaderActive
        && slot.GroupWrites.IsEmpty
        && (slot.LastWriteTick == 0 || (nowTick - slot.LastWriteTick) >= PassiveCheckpointWriteQuietMs);

    private bool IsLegacyVacuumRateLimited(long nowTimestamp)
    {
        lock (_legacyVacuumLock)
        {
            return _hasLegacyVacuumCooldown
                && timeProvider.GetElapsedTime(_lastLegacyVacuumTimestamp, nowTimestamp) < LegacyVacuumCooldown;
        }
    }

    private void RecordLegacyVacuumRun(long nowTimestamp)
    {
        lock (_legacyVacuumLock)
        {
            _hasLegacyVacuumCooldown = true;
            _lastLegacyVacuumTimestamp = nowTimestamp;
        }
    }

    private bool IsLegacyVacuumBackedOff(string databaseKey, long nowTimestamp) =>
        _legacyVacuumBackoffs.TryGetValue(databaseKey, out var entry)
        && timeProvider.GetElapsedTime(entry.CheckedTimestamp, nowTimestamp) < entry.Duration;

    private void RecordLegacyVacuumBackoff(string databaseKey, long nowTimestamp, TimeSpan duration) =>
        _legacyVacuumBackoffs[databaseKey] = new LegacyVacuumBackoff(nowTimestamp, duration);

    private void PruneLegacyVacuumBackoffs(IReadOnlyList<HotDatabaseInfo> hot)
    {
        var live = new HashSet<string>(hot.Count, StringComparer.Ordinal);
        for (var i = 0; i < hot.Count; i++)
        {
            live.Add(hot[i].DatabaseKey);
        }

        foreach (var key in _legacyVacuumBackoffs.Keys)
        {
            if (!live.Contains(key))
            {
                _legacyVacuumBackoffs.TryRemove(key, out _);
            }
        }
    }

    private async ValueTask<GateLease?> TryAcquireGateAsync(string databaseKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_gates.TryAcquire(databaseKey, out var immediate))
        {
            return immediate;
        }

        using var limit = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await _gates.AcquireAsync(databaseKey, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async ValueTask<LegacyAutoVacuumMigration?> TryMigrateLegacyAutoVacuumDatabaseAsync(
        string databaseKey,
        long nowTimestamp,
        CancellationToken cancellationToken)
    {
        var gate = await TryAcquireGateAsync(databaseKey, LegacyVacuumGateTimeout, cancellationToken).ConfigureAwait(false);
        if (gate is null)
        {
            return null;
        }

        await using (gate.ConfigureAwait(false))
        {
            if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
            {
                return null;
            }

            if (slot.State != HotState.Hot
                || !File.Exists(slot.Path)
                || !IsQuietForMaintenance(slot, Environment.TickCount64))
            {
                slot.ExitReader();
                return null;
            }

            var beforeBytes = FileLength(slot.Path);
            if (beforeBytes is < LegacyVacuumMinFileBytes or > LegacyVacuumMaxTotalFileBytes)
            {
                slot.ExitReader();
                return null;
            }

            var opened = await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
            if (opened is not SqliteConnection conn)
            {
                RecordLegacyVacuumBackoff(databaseKey, nowTimestamp, LegacyVacuumBusyRetryBackoff);
                return null;
            }

            await using (conn.ConfigureAwait(false))
            {
                return ExecuteLegacyAutoVacuumMigration(slot, conn, beforeBytes, nowTimestamp, cancellationToken);
            }
        }
    }

    private LegacyAutoVacuumMigration? ExecuteLegacyAutoVacuumMigration(
        DbLeaseSlot slot,
        SqliteConnection conn,
        long beforeBytes,
        long nowTimestamp,
        CancellationToken cancellationToken)
    {
        if (conn.State != System.Data.ConnectionState.Open
            || conn.Handle is not { IsInvalid: false, IsClosed: false } db
            || raw.sqlite3_get_autocommit(db) == 0)
        {
            return null;
        }

        if (!TryReadPragmaInt64(db, "PRAGMA auto_vacuum;", out var autoVacuum)
            || !TryReadPragmaInt64(db, "PRAGMA freelist_count;", out var freelistCount)
            || !TryReadPragmaInt64(db, "PRAGMA page_count;", out var pageCount)
            || !TryReadPragmaInt64(db, "PRAGMA page_size;", out var pageSize))
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumBusyRetryBackoff);
            return null;
        }

        if (autoVacuum != 0)
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumNonLegacyBackoff);
            return null;
        }

        if (pageCount <= 0
            || pageSize <= 0
            || freelistCount < LegacyVacuumMinFreelistPages
            || freelistCount * 10 < pageCount)
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumSmallFreelistBackoff);
            return null;
        }

        var logicalBytes = Math.Max(beforeBytes, pageCount * pageSize);
        var liveBytes = Math.Max(0L, logicalBytes - Math.Max(0L, freelistCount * pageSize));
        var walBytes = FileLength($"{slot.Path}-wal");
        if (liveBytes > LegacyVacuumMaxFileBytes)
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumSmallFreelistBackoff);
            return null;
        }

        if (!HasEnoughFreeSpaceForLegacyVacuum(slot.Path, liveBytes, walBytes))
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumBusyRetryBackoff);
            return null;
        }

        SqliteAdapter.ForgetHandleConfiguration(conn);
        _ = raw.sqlite3_busy_timeout(db, LegacyVacuumBusyTimeoutMs);
        _ = raw.sqlite3_exec(db, DisableMmapPragma);
        _ = raw.sqlite3_exec(db, StorageMigrationTempStoreFilePragma);

        int rc;
        using (cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db))
        {
            rc = raw.sqlite3_exec(db, LegacyAutoVacuumMigrationSql);
        }

        var baseCode = rc & 0xFF;
        if (baseCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (baseCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumBusyRetryBackoff);
            return null;
        }

        if (baseCode != raw.SQLITE_OK)
        {
            RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumCooldown);
            return null;
        }

        RecordLegacyVacuumRun(nowTimestamp);
        RecordLegacyVacuumBackoff(slot.DatabaseKey, nowTimestamp, LegacyVacuumNonLegacyBackoff);

        slot.DrainLivePool();
        SqliteAdapter.ClearPool(slot.Path);

        var afterPageCount = ReadPragmaInt64(db, "PRAGMA page_count;");
        var truncated = false;
        if (!cancellationToken.IsCancellationRequested)
        {
            _ = raw.sqlite3_busy_timeout(db, LegacyVacuumCheckpointBusyTimeoutMs);
            var checkpointRc = raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_TRUNCATE, out var logFrames, out var doneFrames);
            truncated = (checkpointRc & 0xFF) == raw.SQLITE_OK && doneFrames >= logFrames;
        }

        var afterFileBytes = FileLength(slot.Path);
        var estimatedBytes = afterPageCount > 0 ? afterPageCount * pageSize : afterFileBytes;
        var afterBytes = truncated && afterFileBytes > 0 ? afterFileBytes : estimatedBytes;
        slot.SetCleanHydrated(null);
        if (afterFileBytes > 0)
        {
            slot.SetDiskBytes(afterFileBytes);
        }

        return new LegacyAutoVacuumMigration(slot.DatabaseKey, beforeBytes, afterBytes);
    }

    private static LegacyVacuumHeaderCheck ProbeLegacyVacuumHeader(string path, long fileBytes, long walBytes, out long liveBytes)
    {
        liveBytes = fileBytes;
        Span<byte> header = stackalloc byte[100];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
            {
                return LegacyVacuumHeaderCheck.Candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LegacyVacuumHeaderCheck.Candidate;
        }

        if (!header[..16].SequenceEqual(SqliteHeaderMagic))
        {
            return LegacyVacuumHeaderCheck.Candidate;
        }

        var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header[16..18]);
        var pageSize = rawPageSize == 1 ? 65_536L : rawPageSize;
        var freelistPages = (long)BinaryPrimitives.ReadUInt32BigEndian(header[36..40]);
        if (pageSize > 0)
        {
            liveBytes = Math.Max(0L, fileBytes - freelistPages * pageSize);
        }

        if (walBytes > 0)
        {
            return LegacyVacuumHeaderCheck.Candidate;
        }

        var largestRootBtreePage = BinaryPrimitives.ReadUInt32BigEndian(header[52..56]);
        if (largestRootBtreePage != 0)
        {
            return LegacyVacuumHeaderCheck.SkipNonLegacy;
        }

        var pageCount = (long)BinaryPrimitives.ReadUInt32BigEndian(header[28..32]);
        if (pageCount <= 0)
        {
            return LegacyVacuumHeaderCheck.Candidate;
        }

        return freelistPages >= LegacyVacuumMinFreelistPages && freelistPages * 10 >= pageCount
            ? LegacyVacuumHeaderCheck.Candidate
            : LegacyVacuumHeaderCheck.SkipSmallFreelist;
    }

    private static bool HasEnoughFreeSpaceForLegacyVacuum(string dbPath, long liveBytes, long walBytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            var requiredDbBytes = checked(liveBytes * 3 + walBytes + LegacyVacuumFreeSpaceHeadroomBytes);
            if (new DriveInfo(directory).AvailableFreeSpace <= requiredDbBytes)
            {
                return false;
            }

            var tempPath = Path.GetTempPath();
            if (string.IsNullOrEmpty(tempPath))
            {
                return false;
            }

            var requiredTempBytes = checked(liveBytes + LegacyVacuumFreeSpaceHeadroomBytes);
            return new DriveInfo(tempPath).AvailableFreeSpace > requiredTempBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return false;
        }
    }

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

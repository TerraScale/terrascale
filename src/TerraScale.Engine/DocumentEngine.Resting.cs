using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public bool TryTakeLeftTransaction([NotNullWhen(true)] out string? databaseKey) => _hot.LeftTransactions.TryDequeue(out databaseKey);

    public async ValueTask<int> RestQuietDatabasesAsync(TimeSpan quietFor, CancellationToken cancellationToken)
    {
        var quietSince = timeProvider.GetTimestamp() - (long)(quietFor.TotalSeconds * timeProvider.TimestampFrequency);
        var rested = 0;
        foreach (var hot in _hot.Snapshot())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsPlatformDatabaseKey(hot.DatabaseKey)
                || _hot.Peek(hot.DatabaseKey) is not { RestsWithEmptyLog: false } quiet
                || quiet.LastAccessTimestamp > quietSince)
            {
                continue;
            }

            if (StandaloneCheck?.Invoke() == true)
            {
                var now = timeProvider.GetUtcNow();
                var plan = new OpLogCompactionPlan(quiet.RestoreEpoch, [], now, now, 0, 500, 200, TimeSpan.Zero)
                {
                    CompactLiveWrites = true,
                    Standalone = true,
                };
                _ = await CompactOpLogAsync(hot.DatabaseKey, plan, cancellationToken).ConfigureAwait(false);
            }

            if (!_gates.TryAcquire(hot.DatabaseKey, out var gate))
            {
                continue;
            }

            await using var held = gate.ConfigureAwait(false);
            if (_hot.Peek(hot.DatabaseKey) is { } slot
                && slot.TryRest(() => !slot.IsSettling && !slot.IsGroupLeaderActive && slot.GroupWrites.IsEmpty && slot.LastAccessTimestamp <= quietSince
                    && Environment.TickCount64 - slot.LastWriteTick >= (long)quietFor.TotalMilliseconds))
            {
                rested++;
            }
        }

        if (rested > 0)
        {
            ReturnFreeMemory();
        }

        return rested;
    }

    private const int IncrementalVacuumBusyTimeoutMs = 50;
    private const string IncrementalVacuumPragma = "PRAGMA incremental_vacuum(256);";

    private static SqliteCheckpointOutcome? CheckpointOnKeptConnection(DbLeaseSlot slot, bool tryIncrementalVacuum)
    {
        if (!slot.TryAcquireRawSlot())
        {
            return null;
        }

        if (!slot.TryPopRawLive(out var kept))
        {
            slot.ReleaseRawSlot();
            return null;
        }

        var rc = raw.sqlite3_wal_checkpoint_v2(kept.Handle, null, raw.SQLITE_CHECKPOINT_PASSIVE, out var logFrames, out var doneFrames);
        var baseCode = rc & 0xFF;
        var errorDetail = baseCode is raw.SQLITE_OK or raw.SQLITE_BUSY or raw.SQLITE_LOCKED
            ? null
            : raw.sqlite3_errmsg(kept.Handle).utf8_to_string();
        if (tryIncrementalVacuum && baseCode == raw.SQLITE_OK && logFrames == doneFrames)
        {
            TryIncrementalVacuumRaw(kept.Handle);
        }

        slot.ReturnRawLive(kept);
        return baseCode switch
        {
            raw.SQLITE_OK => new SqliteCheckpointed(logFrames == doneFrames),
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => new SqliteBusy("The write-ahead log is in use."),
            _ => new SqliteStorageFailure(
                string.IsNullOrWhiteSpace(errorDetail)
                    ? $"Checkpoint failed with code {rc}."
                    : $"Checkpoint failed with code {rc}: {errorDetail}"),
        };
    }

    private static void TryIncrementalVacuumRaw(sqlite3 db)
    {
        if (raw.sqlite3_get_autocommit(db) == 0)
        {
            return;
        }

        if (ReadPragmaInt64(db, "PRAGMA auto_vacuum;") != 2
            || ReadPragmaInt64(db, "PRAGMA freelist_count;") <= 0)
        {
            return;
        }

        _ = raw.sqlite3_busy_timeout(db, IncrementalVacuumBusyTimeoutMs);
        try
        {
            _ = raw.sqlite3_exec(db, IncrementalVacuumPragma);
        }
        finally
        {
            _ = raw.sqlite3_busy_timeout(db, SqliteAdapter.BusyTimeoutMilliseconds);
        }
    }

    private static async ValueTask<SqliteOpenOutcome> OpenExistingTrackedAsync(DbLeaseSlot slot, CancellationToken cancellationToken)
    {
        if (slot.State != HotState.Hot || !File.Exists(slot.Path))
        {
            slot.ExitReader();
            return new SqliteStorageFailure($"Database file '{slot.Path}' does not exist.");
        }

        slot.WakeUp();
        SqliteOpenOutcome opened;
        try
        {
            opened = await SqliteAdapter.OpenDirectAsync(slot.Path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            slot.ExitReader();
            throw;
        }

        return opened switch
        {
            SqliteConnection conn => slot.Track(conn),
            SqliteBusy b => ExitReader(slot, b),
            SqliteStorageFailure f => ExitReader(slot, f),
        };
    }

    private static long ReadPragmaInt64(sqlite3 db, string pragma) =>
        TryReadPragmaInt64(db, pragma, out var value) ? value : 0;

    private static bool TryReadPragmaInt64(sqlite3 db, string pragma, out long value)
    {
        if (raw.sqlite3_prepare_v2(db, pragma, out var stmt) != raw.SQLITE_OK)
        {
            value = 0;
            return false;
        }

        using (stmt)
        {
            if (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
            {
                value = raw.sqlite3_column_int64(stmt, 0);
                return true;
            }
        }

        value = 0;
        return false;
    }
}

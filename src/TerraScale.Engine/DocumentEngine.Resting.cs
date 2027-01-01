using System.Diagnostics.CodeAnalysis;
using SQLitePCL;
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

    private static SqliteCheckpointOutcome? CheckpointOnKeptConnection(DbLeaseSlot slot)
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
        slot.ReturnRawLive(kept);
        return rc switch
        {
            raw.SQLITE_OK => new SqliteCheckpointed(logFrames == doneFrames),
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => new SqliteBusy("The write-ahead log is in use."),
            _ => new SqliteStorageFailure($"Checkpoint failed with code {rc}."),
        };
    }
}

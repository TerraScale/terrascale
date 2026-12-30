using System.Collections.Concurrent;
using System.Globalization;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string LogLifeKey = "log_life";
    private const string LogLifeSinceKey = "log_life_since";

    private readonly ConcurrentDictionary<string, long> _logLives = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _logsRead = new(StringComparer.Ordinal);
    private long _powerLosses;

    public void NotePowerLosses(long lastLoss) => Volatile.Write(ref _powerLosses, lastLoss);

    public bool ReadsLogLife(string databaseKey, string peerNode, long life) =>
        _logsRead.TryGetValue(databaseKey, out var read) && read.TryGetValue(peerNode, out var known) && known == life;

    private void ForgetLogLives(string databaseKey)
    {
        _logLives.TryRemove(databaseKey, out _);
        _logsRead.TryRemove(databaseKey, out _);
    }

    public async ValueTask<PeerCursorOutcome> ReadLogLifeAsync(string databaseKey, bool keep = false, CancellationToken cancellationToken = default)
    {
        if (!keep && _logLives.TryGetValue(databaseKey, out var known))
        {
            return known;
        }

        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var read = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            HotConnectionScope scope => await ReadLogLifeAsync(scope, Volatile.Read(ref _powerLosses), keep, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
        if (read is long life)
        {
            _logLives[databaseKey] = life;
        }

        return read;
    }

    private static async ValueTask<PeerCursorOutcome> ReadLogLifeAsync(HotConnectionScope scope, long powerLosses, bool keep, CancellationToken cancellationToken)
    {
        using (scope)
        {
            if (await ReadMetaLongAsync(scope.Connection, null, LogLifeKey, cancellationToken).ConfigureAwait(false) is not long life
                || await ReadMetaLongAsync(scope.Connection, null, LogLifeSinceKey, cancellationToken).ConfigureAwait(false) is not long since)
            {
                return new StorageFailure("The identity of the change log cannot be read.");
            }

            if (life != 0 && since == powerLosses)
            {
                return life;
            }

            var next = life != 0 && keep ? life : Random.Shared.NextInt64(1, long.MaxValue);
            var failure = MapReplicationWriteFailure(await WriteMetaAsync(scope.Connection, null, LogLifeKey, next.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false))
                ?? MapReplicationWriteFailure(await WriteMetaAsync(scope.Connection, null, LogLifeSinceKey, powerLosses.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false));
            return failure is { } unwritten ? unwritten : next;
        }
    }

    public async ValueTask<CheckWatermarkOutcome> TrackLogLifeAsync(string databaseKey, string peerNode, long life, CancellationToken cancellationToken = default)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var tracked = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            HotConnectionScope scope => await TrackLogLifeAsync(scope, peerNode, life, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
        if (tracked is bool)
        {
            _logsRead.GetOrAdd(databaseKey, static _ => new ConcurrentDictionary<string, long>(StringComparer.Ordinal))[peerNode] = life;
        }

        return tracked;
    }

    private static async ValueTask<CheckWatermarkOutcome> TrackLogLifeAsync(HotConnectionScope scope, string peerNode, long life, CancellationToken cancellationToken)
    {
        using (scope)
        {
            var key = $"log_read:{peerNode}";
            if (await ReadMetaLongAsync(scope.Connection, null, key, cancellationToken).ConfigureAwait(false) is not long known
                || await ReadPeerCursorAsync(scope.Connection, null, peerNode, cancellationToken).ConfigureAwait(false) is not long cursor)
            {
                return new StorageFailure("The log of another server cannot be compared.");
            }

            if (known == life)
            {
                return false;
            }

            if (cursor > 0 && MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                    scope.Connection, transaction: null, RereadPeerSql, [("@peer", peerNode)], cancellationToken).ConfigureAwait(false)) is { } kept)
            {
                return kept;
            }

            return MapReplicationWriteFailure(await WriteMetaAsync(scope.Connection, null, key, life.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false)) is { } failure
                ? failure
                : cursor > 0;
        }
    }
}

using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string NextPendingDeleteSql = "SELECT next_attempt_at FROM _ts_pending_db_deletes ORDER BY next_attempt_at ASC LIMIT 1;";

    private static readonly TimeSpan ShortestPendingDeletePause = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LongestPendingDeletePause = TimeSpan.FromSeconds(30);

    private readonly Channel<bool> _pendingDeletesWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public async ValueTask WaitForPendingDatabaseDeletesAsync(CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var woken = _pendingDeletesWake.Reader.WaitToReadAsync(stop.Token).AsTask();
        if (!woken.IsCompleted && await PauseBeforeNextPendingDeleteAsync(cancellationToken).ConfigureAwait(false) is { } pause)
        {
            await Task.WhenAny(woken, Task.Delay(pause, timeProvider, stop.Token)).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            await woken.ConfigureAwait(false);
        }

        _pendingDeletesWake.Reader.TryRead(out _);
    }

    private void WakePendingDatabaseDeletes() => _pendingDeletesWake.Writer.TryWrite(true);

    private async ValueTask<TimeSpan?> PauseBeforeNextPendingDeleteAsync(CancellationToken cancellationToken)
    {
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return null;
        }

        var opened = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return LongestPendingDeletePause;
        }

        await using (conn)
        {
            var next = await SqliteAdapter.QueryAsync(conn, transaction: null, NextPendingDeleteSql, [], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
            return next switch
            {
                IReadOnlyList<string> { Count: 0 } => null,
                IReadOnlyList<string> rows => PauseUntil(rows[0]),
                SqliteBusy => LongestPendingDeletePause,
                SqliteStorageFailure => LongestPendingDeletePause,
            };
        }
    }

    private TimeSpan PauseUntil(string nextAttemptAt)
    {
        var pause = nextAttemptAt.Length == 0 ? TimeSpan.Zero : QueryCompiler.ParseTimestamp(nextAttemptAt) - timeProvider.GetUtcNow();
        return pause < ShortestPendingDeletePause ? ShortestPendingDeletePause
            : pause > LongestPendingDeletePause ? LongestPendingDeletePause
            : pause;
    }
}

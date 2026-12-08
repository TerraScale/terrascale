using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public const int ColdPageSize = 500;

    public static readonly TimeSpan HydrationSpacing = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, byte> _hydrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unreadableLoggedAt = new(StringComparer.Ordinal);
    private readonly Channel<bool> _hydrationWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    private const string ColdCatalog = "cold database catalog";

    private async ValueTask RequestColdAsync(DateTimeOffset window, IReadOnlySet<string> silent, CancellationToken cancellationToken)
    {
        var evictedBy = window - SeekSlack;
        string? after = null;
        var requested = false;
        while (true)
        {
            var listed = await tiers.ListLocalColdPageAsync(after, ColdPageSize, cancellationToken);
            var page = listed switch
            {
                IReadOnlyList<DatabaseStorageState> states => states,
                TierStorageFailure failure => FailedCold(failure.Message),
            };
            if (page is null)
            {
                return;
            }

            foreach (var state in page)
            {
                if ((state.LastEvictedAt is not { } evicted || evicted >= evictedBy)
                    && TryParseDatabaseKey(state.DatabaseKey, out var projectId, out _)
                    && _projects.TryGetValue(projectId, out var project)
                    && project.OpLogHooks.Length > 0
                    && !engine.DatabaseExists(state.DatabaseKey)
                    && !ColdCovered(state, silent))
                {
                    requested |= _hydrations.TryAdd(state.DatabaseKey, 0);
                }
            }

            if (page.Count < ColdPageSize)
            {
                break;
            }

            after = page[^1].DatabaseKey;
        }

        if (requested)
        {
            _hydrationWake.Writer.TryWrite(true);
        }
    }

    private bool ColdCovered(DatabaseStorageState state, IReadOnlySet<string> silent)
    {
        foreach (var origin in silent)
        {
            if (!_covered.TryGetValue((state.DatabaseKey, origin), out var start)
                || start.RestoreEpoch != state.RestoreEpoch
                || start.AfterSeq < state.LastSeq)
            {
                return false;
            }
        }

        return true;
    }

    private async Task RunHydrationsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _hydrationWake.Reader.WaitToReadAsync(stoppingToken);
                _hydrationWake.Reader.TryRead(out _);
                foreach (var key in Drain(_hydrations).Order(StringComparer.Ordinal))
                {
                    await HydrateForCoverAsync(key, stoppingToken);
                    await Task.Delay(HydrationSpacing, time, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogHydrationLoopFailed(logger, ex);
                try
                {
                    await Task.Delay(HydrationSpacing, time, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async ValueTask HydrateForCoverAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var ensured = await engine.EnsureLocalAsync(databaseKey, cancellationToken);
        var covered = ensured switch
        {
            DbHydrated hydrated => Hydrated(hydrated, (long)time.GetElapsedTime(started).TotalMilliseconds),
            DbAlreadyLocal => true,
            DbNotInColdStore => Unreadable(databaseKey, "it is listed as cold here but the cold store has no snapshot of it"),
            TerraScale.Engine.StorageFailure failure => Unreadable(databaseKey, failure.Detail),
        };
        if (covered)
        {
            Interlocked.Exchange(ref _coverSoon, 1);
            _outboxWake.Writer.TryWrite(true);
        }
    }

    private bool Hydrated(DbHydrated hydrated, long elapsedMs)
    {
        LogHydratedForCover(logger, hydrated.DatabaseKey, hydrated.SizeBytes, elapsedMs);
        return true;
    }

    private bool Unreadable(string databaseKey, string detail)
    {
        var now = time.GetUtcNow();
        var logged = _unreadableLoggedAt.GetOrAdd(databaseKey, DateTimeOffset.MinValue);
        if (now - logged >= CoverInterval && _unreadableLoggedAt.TryUpdate(databaseKey, now, logged))
        {
            LogCoverUnreadable(logger, databaseKey, detail);
        }

        return false;
    }

    private IReadOnlyList<DatabaseStorageState>? FailedCold(string detail)
    {
        Unreadable(ColdCatalog, detail);
        return null;
    }

    [LoggerMessage(EventId = 7726, Level = LogLevel.Warning, Message = "Webhook coverage of a silent node could not read {Database}: {Detail}; events committed there by that node are not covered yet, retrying every minute")]
    private static partial void LogCoverUnreadable(ILogger logger, string database, string detail);

    [LoggerMessage(EventId = 7727, Level = LogLevel.Information, Message = "Hydrated cold database {Database} ({Bytes} bytes in {ElapsedMs} ms) to cover webhook events of a silent node; it tiers again as usual")]
    private static partial void LogHydratedForCover(ILogger logger, string database, long bytes, long elapsedMs);

    [LoggerMessage(EventId = 7728, Level = LogLevel.Error, Message = "Webhook coverage hydration loop failed")]
    private static partial void LogHydrationLoopFailed(ILogger logger, Exception exception);
}

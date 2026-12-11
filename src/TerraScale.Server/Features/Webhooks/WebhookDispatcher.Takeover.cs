namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher
{
    public const int MaxAdoptBatchesPerPass = 20;

    public static readonly TimeSpan TakeoverInterval = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan OriginScanInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan StampMaxBackoff = TimeSpan.FromSeconds(30);

    private bool HeldForSettle(DateTimeOffset? nextAttemptAt, DateTimeOffset now) =>
        nextAttemptAt is { } due
        && due <= now - WebhookTakeover.Grace
        && !_takeover.IsSettled();

    private async Task TakeOverIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextTakeoverAt)
        {
            return;
        }

        _nextTakeoverAt = now + TakeoverInterval;
        if (!_takeover.IsSettled())
        {
            return;
        }

        var cutoff = now - WebhookTakeover.Grace;
        var origins = new HashSet<string>(_takeover.KnownOrigins(), StringComparer.Ordinal);
        if (now >= _nextOriginScanAt)
        {
            _nextOriginScanAt = now + OriginScanInterval;
            var listed = await _store.ListOpenOriginsAsync(cutoff, cancellationToken);
            origins.UnionWith(listed switch
            {
                IReadOnlyList<string> found => found,
                WebhookStorageFailure failure => LogOriginsFailure(failure),
            });
        }

        foreach (var origin in origins.Order(StringComparer.Ordinal))
        {
            if (_takeover.MayCover(origin, now))
            {
                await AdoptFromAsync(origin, cutoff, cancellationToken);
            }
        }
    }

    private async Task AdoptFromAsync(string origin, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var batch = 0; batch < MaxAdoptBatchesPerPass; batch++)
        {
            var adopted = await _store.AdoptDeliveriesAsync(origin, NodeId, cutoff, cancellationToken);
            var count = adopted switch
            {
                int moved => moved,
                WebhookStorageFailure failure => LogAdoptFailure(failure),
            };
            total += count;
            if (count < WebhookStore.MaxDeliveriesPerTransaction)
            {
                break;
            }
        }

        if (total > 0)
        {
            var silentSince = _takeover.LastHeard(origin);
            LogAdopted(_logger, total, origin, silentSince);
            Reconcile();
        }
    }

    private async Task SettleLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await _takeover.RefreshAsync(stoppingToken))
                {
                    Reconcile();
                }

                await Task.Delay(_config.PollInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSettleLoopFailed(_logger, ex);
                await DelayQuietlyAsync(StampMaxBackoff, stoppingToken);
            }
        }
    }

    private async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, _time, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task StampLoopAsync(CancellationToken stoppingToken)
    {
        var started = _time.GetTimestamp();
        var stamped = 0;
        var failures = 0;
        while (true)
        {
            int? moved;
            try
            {
                moved = await StampBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogStampLoopFailed(_logger, ex);
                moved = null;
            }

            if (moved is 0)
            {
                if (stamped > 0)
                {
                    var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
                    LogStamped(_logger, stamped, elapsed);
                }

                return;
            }

            if (moved is { } count)
            {
                stamped += count;
                failures = 0;
                continue;
            }

            var backoff = TimeSpan.FromTicks(Math.Min(StampMaxBackoff.Ticks, _config.PollInterval.Ticks << Math.Min(failures++, 5)));
            await DelayQuietlyAsync(backoff, stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async ValueTask<int?> StampBatchAsync(CancellationToken cancellationToken)
    {
        var listed = await _store.ListUnstampedAsync(NodeId, WebhookStore.MaxDeliveriesPerTransaction, cancellationToken);
        var rows = listed switch
        {
            IReadOnlyList<WebhookDueDelivery> found => found,
            WebhookStorageFailure failure => LogDueFailure(failure),
        };
        if (rows is null)
        {
            return null;
        }

        if (rows.Count == 0)
        {
            return 0;
        }

        var reserved = Reserve(rows);
        if (reserved.Count == 0)
        {
            return null;
        }

        try
        {
            var outcome = await _store.StampAsync([.. reserved.Select(static row => row.Id)], NodeId, cancellationToken);
            return outcome switch
            {
                int count => Rescheduled(reserved, count),
                WebhookStorageFailure failure => StampFailed(failure),
            };
        }
        finally
        {
            Release(reserved);
        }
    }

    private List<WebhookDueDelivery> Reserve(IReadOnlyList<WebhookDueDelivery> rows)
    {
        var reserved = new List<WebhookDueDelivery>(rows.Count);
        lock (_inFlightGate)
        {
            foreach (var row in rows)
            {
                if (_inFlight.Add(row.Id))
                {
                    reserved.Add(row);
                }
            }
        }

        return reserved;
    }

    private void Release(List<WebhookDueDelivery> reserved)
    {
        var now = _time.GetUtcNow();
        lock (_inFlightGate)
        {
            foreach (var row in reserved)
            {
                _inFlight.Remove(row.Id);
                RecordEndedLocked(row.Id, row.Record?.CreatedAt ?? now);
            }
        }
    }

    private int? StampFailed(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return null;
    }

    private int Rescheduled(List<WebhookDueDelivery> reserved, int count)
    {
        var now = _time.GetUtcNow();
        lock (_inFlightGate)
        {
            foreach (var row in reserved)
            {
                ScheduleLocked(row.WebhookId, row.ProjectId, row.NextAttemptAt ?? now, FoundOpen, needsStoreScan: true);
            }
        }

        _wakeup.Writer.TryWrite(true);
        return Math.Max(1, count);
    }

    private string[] LogOriginsFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
    }
}

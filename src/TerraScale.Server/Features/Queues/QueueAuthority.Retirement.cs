namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private static readonly TimeSpan RetirementRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetirementIdleRetry = TimeSpan.FromSeconds(5);

    private Task _retirementHandover = Task.CompletedTask;
    private long _retirementRetryAt;
    private long _sealedSince;

    internal bool TakesQueues => !_replication.Retirement.Sealed;

    private bool RetirementIsRecent
    {
        get
        {
            if (TakesQueues) { return false; }
            var now = _time.GetTimestamp();
            var since = Interlocked.CompareExchange(ref _sealedSince, now, 0);
            return since == 0 || _time.GetElapsedTime(since, now) < HandoverIsRecent;
        }
    }

    private void HandOverWhenRetiring()
    {
        if (TakesQueues)
        {
            Interlocked.Exchange(ref _sealedSince, 0);
            return;
        }
        _ = RetirementIsRecent;
        if (IsStopUnderWay() || !_retirementHandover.IsCompleted || _time.GetTimestamp() < _retirementRetryAt) { return; }
        var owned = OwnedDatabases();
        if (owned.Count > 0) { _retirementHandover = Task.Run(() => HandOverForRetirementAsync(owned), CancellationToken.None); }
    }

    private async Task HandOverForRetirementAsync(List<(string DbKey, CachedOwner Entry)> owned)
    {
        var started = _time.GetTimestamp();
        using var overall = new CancellationTokenSource(HandoverDeadline, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(overall.Token, _stopCts.Token);
        HandoverResult? result = null;
        try { result = await HandOverAsync(owned, started, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally
        {
            _retirementRetryAt = _time.GetTimestamp() + ToTicks(result is { HandedOver: > 0 } ? RetirementRetry : RetirementIdleRetry);
            if (!IsStopUnderWay())
            {
                foreach (var (dbKey, _) in owned) { AllowCallsAgain(dbKey); }
            }
        }
    }

    private bool IsStopUnderWay()
    {
        lock (_handoverLock) { return _handoverTask is not null || Volatile.Read(ref _stopping) != 0; }
    }

    private void AllowCallsAgain(string dbKey)
    {
        while (_dbOwners.TryGetValue(dbKey, out var cur)
            && cur.Draining
            && QueueOwnerEncoding.IsServing(cur.Payload)
            && string.Equals(cur.Payload.Owner, _config.Node, StringComparison.Ordinal))
        {
            if (!_dbOwners.TryUpdate(dbKey, WithTimes(cur, cur with { Draining = false, LocalLeaseGeneration = 0 }), cur)) { continue; }
            AnnounceSettled(dbKey);
            return;
        }
    }
}

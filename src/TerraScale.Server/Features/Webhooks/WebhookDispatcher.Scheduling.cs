namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher
{
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);

    public const int ReconcilePageSize = 200;

    private readonly Dictionary<string, ScheduledHook> _schedule = new(StringComparer.Ordinal);

    private long _scheduleVersion;

    private const long FreshEvents = 0;

    private const long FoundOpen = 1;

    private long _servedSequence = FoundOpen;

    public const int OldestPickEvery = 4;

    private const int MaxEndedHistory = 4096;

    private const int MaxReadyDeliveries = 2048;

    private readonly Dictionary<string, Queue<WebhookDueDelivery>> _readyByHook = new(StringComparer.Ordinal);

    private readonly HashSet<string> _readyIds = new(StringComparer.Ordinal);

    private readonly Dictionary<string, long> _endedAtSeq = new(StringComparer.Ordinal);

    private readonly Queue<(string Id, long Seq, DateTimeOffset CreatedAt)> _endedOrder = new();

    private int _readyCount;

    private long _endFlightSeq;

    private long _endedHistoryFloor;

    private DateTimeOffset _endedMaxEvictedCreatedAt = DateTimeOffset.MinValue;

    private long _picks;

    private enum FlightBeginResult
    {
        Started,
        AlreadyHandled,
        CapacityOrBreaker,
    }

    private readonly record struct ScheduledHook(string ProjectId, DateTimeOffset DueAt, long Version, long Served, bool NeedsStoreScan);

    private readonly record struct DueHook(WebhookHookRef Hook, long Version, DateTimeOffset DueAt, bool NeedsStoreScan);

    public void Schedule(IEnumerable<NewWebhookDelivery> deliveries)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        lock (_inFlightGate)
        {
            foreach (var delivery in deliveries)
            {
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt, FreshEvents, needsStoreScan: true);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    public void ScheduleCreated(IReadOnlyList<WebhookDeliveryRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        lock (_inFlightGate)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var dueAt = record.NextAttemptAt ?? now;
                var queued = false;
                if (_readyCount < MaxReadyDeliveries
                    && string.Equals(record.OriginNode, NodeId, StringComparison.Ordinal)
                    && WebhookDeliveryStatus.IsOpen(record.Status)
                    && dueAt <= now
                    && !IsBreakerOpen(record.WebhookId, now)
                    && !_inFlight.Contains(record.Id)
                    && !_endedAtSeq.ContainsKey(record.Id)
                    && record.CreatedAt > _endedMaxEvictedCreatedAt
                    && _readyIds.Add(record.Id))
                {
                    if (!_readyByHook.TryGetValue(record.WebhookId, out var queue))
                    {
                        queue = new Queue<WebhookDueDelivery>();
                        _readyByHook[record.WebhookId] = queue;
                    }

                    queue.Enqueue(new WebhookDueDelivery(record.Id, record.WebhookId, record.ProjectId, record.NextAttemptAt) { Record = record });
                    _readyCount++;
                    queued = true;
                }

                ScheduleLocked(record.WebhookId, record.ProjectId, dueAt, FreshEvents, needsStoreScan: !queued);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void Schedule(string webhookId, string projectId, DateTimeOffset dueAt)
    {
        lock (_inFlightGate)
        {
            ScheduleLocked(webhookId, projectId, dueAt, _servedSequence, needsStoreScan: true);
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void ScheduleLocked(string webhookId, string projectId, DateTimeOffset dueAt, long served, bool needsStoreScan)
    {
        var version = ++_scheduleVersion;
        _schedule[webhookId] = _schedule.TryGetValue(webhookId, out var current)
            ? current with
            {
                DueAt = current.DueAt < dueAt ? current.DueAt : dueAt,
                Version = version,
                Served = served == FreshEvents ? FreshEvents : current.Served,
                NeedsStoreScan = current.NeedsStoreScan || needsStoreScan,
            }
            : new ScheduledHook(projectId, dueAt, version, served, needsStoreScan);
    }

    private void Reconcile() => _reconcileWakeup.Writer.TryWrite(true);

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        if (FreeDeliverySlots() == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        DateTimeOffset? heldBy = _takeover.IsSettled() ? null : now - WebhookTakeover.Grace;
        var fresh = DueHooks(now);
        DueHook[] oldest = [.. fresh.OrderBy(static due => due.DueAt)];
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var freshAt = 0;
        var oldestAt = 0;
        while (NextDue(fresh, oldest, visited, ref freshAt, ref oldestAt) is { } due)
        {
            var (slots, hookFlights) = SlotsFor(due.Hook, now);
            if (slots < 0)
            {
                break;
            }

            if (slots == 0)
            {
                continue;
            }

            _picks++;
            var readyLimit = due.NeedsStoreScan ? slots - 1 : slots;
            var (readyLaunch, readyRemaining, readyNeedsScan) = DrainReady(due.Hook, now, readyLimit);
            for (var i = 0; i < readyLaunch.Count; i++)
            {
                var readyDelivery = readyLaunch[i];
                var token = _deliveryCancellation.Token;
                Track(Task.Run(() => RunAsync(readyDelivery, token), CancellationToken.None));
            }

            if (!due.NeedsStoreScan && !readyNeedsScan)
            {
                Settle(due, readyRemaining ? now : null, served: true, clearStoreScan: false);
                continue;
            }

            (slots, hookFlights) = SlotsFor(due.Hook, now);
            if (slots <= 0)
            {
                Settle(due, now, served: true, clearStoreScan: false);
                if (slots < 0)
                {
                    break;
                }

                continue;
            }

            var queryStartSeq = CurrentEndFlightSeq();
            var limit = slots + hookFlights;
            var listed = await _store.ListOpenForHookAsync(due.Hook, NodeId, limit, heldBy, stoppingToken);
            var open = listed switch
            {
                IReadOnlyList<WebhookDueDelivery> rows => rows,
                WebhookStorageFailure failure => LogDueFailure(failure),
            };
            if (open is null)
            {
                Settle(due, now + _config.PollInterval, served: false, clearStoreScan: false);
                continue;
            }

            DateTimeOffset? later = null;
            var blocked = false;
            foreach (var candidate in open)
            {
                if (candidate.NextAttemptAt is { } next && next > now)
                {
                    later = next;
                    break;
                }

                if (HeldForSettle(candidate.NextAttemptAt, _time.GetUtcNow()))
                {
                    continue;
                }

                var begin = TryBeginFlight(candidate, now, queryStartSeq, out var delivery);
                if (begin == FlightBeginResult.Started)
                {
                    var token = _deliveryCancellation.Token;
                    Track(Task.Run(() => RunAsync(delivery, token), CancellationToken.None));
                }
                else if (begin == FlightBeginResult.CapacityOrBreaker)
                {
                    blocked = true;
                }
            }

            var keepDue = blocked || readyRemaining || (later is null && open.Count >= limit);
            Settle(due, keepDue ? now : later, served: true, clearStoreScan: !keepDue && later is null);
        }
    }

    private (List<WebhookDueDelivery> Launch, bool Remaining, bool NeedsScan) DrainReady(WebhookHookRef hook, DateTimeOffset now, int limit)
    {
        List<WebhookDueDelivery>? launch = null;
        var remaining = false;
        var needsScan = false;
        lock (_inFlightGate)
        {
            if (!_readyByHook.TryGetValue(hook.WebhookId, out var queue))
            {
                return ([], false, false);
            }

            if (IsBreakerOpen(hook.WebhookId, now))
            {
                while (queue.TryDequeue(out var dropped))
                {
                    _readyIds.Remove(dropped.Id);
                    _readyCount--;
                }

                _readyByHook.Remove(hook.WebhookId);
                return ([], false, true);
            }

            while (queue.Count > 0)
            {
                var candidate = queue.Peek();
                if ((candidate.NextAttemptAt is { } next && next > now) || HeldForSettle(candidate.NextAttemptAt, now))
                {
                    queue.Dequeue();
                    _readyIds.Remove(candidate.Id);
                    _readyCount--;
                    needsScan = true;
                    continue;
                }

                if (_inFlight.Contains(candidate.Id) || _endedAtSeq.ContainsKey(candidate.Id))
                {
                    queue.Dequeue();
                    _readyIds.Remove(candidate.Id);
                    _readyCount--;
                    continue;
                }

                if ((launch?.Count ?? 0) >= limit || !TryBeginFlightLocked(candidate, now))
                {
                    remaining = true;
                    break;
                }

                queue.Dequeue();
                _readyIds.Remove(candidate.Id);
                _readyCount--;
                if (candidate.Record is { } record && record.CreatedAt <= _endedMaxEvictedCreatedAt)
                {
                    candidate = candidate with { Record = null };
                }

                (launch ??= []).Add(candidate);
            }

            if (queue.Count == 0)
            {
                _readyByHook.Remove(hook.WebhookId);
            }
            else
            {
                remaining = true;
            }
        }

        return (launch ?? [], remaining, needsScan);
    }

    private long CurrentEndFlightSeq()
    {
        lock (_inFlightGate)
        {
            return _endFlightSeq;
        }
    }

    private void RecordEndedLocked(string deliveryId, DateTimeOffset createdAt)
    {
        var seq = ++_endFlightSeq;
        _endedAtSeq[deliveryId] = seq;
        _endedOrder.Enqueue((deliveryId, seq, createdAt));
        while (_endedOrder.Count > MaxEndedHistory)
        {
            var (oldId, oldSeq, oldCreatedAt) = _endedOrder.Dequeue();
            _endedHistoryFloor = oldSeq;
            if (oldCreatedAt > _endedMaxEvictedCreatedAt)
            {
                _endedMaxEvictedCreatedAt = oldCreatedAt;
            }

            if (_endedAtSeq.TryGetValue(oldId, out var latest) && latest == oldSeq)
            {
                _endedAtSeq.Remove(oldId);
            }
        }
    }

    private DueHook? NextDue(DueHook[] fresh, DueHook[] oldest, HashSet<string> visited, ref int freshAt, ref int oldestAt)
    {
        var oldestTurn = _picks % OldestPickEvery == OldestPickEvery - 1;
        if (oldestTurn && Unvisited(oldest, visited, ref oldestAt) is { } old)
        {
            return old;
        }

        return Unvisited(fresh, visited, ref freshAt) ?? Unvisited(oldest, visited, ref oldestAt);
    }

    private static DueHook? Unvisited(DueHook[] hooks, HashSet<string> visited, ref int at)
    {
        while (at < hooks.Length)
        {
            var hook = hooks[at++];
            if (visited.Add(hook.Hook.WebhookId))
            {
                return hook;
            }
        }

        return null;
    }

    private DueHook[] DueHooks(DateTimeOffset now)
    {
        lock (_inFlightGate)
        {
            return [.. _schedule
                .Where(pair => pair.Value.DueAt <= now)
                .OrderBy(static pair => pair.Value.Served)
                .ThenBy(static pair => pair.Value.DueAt)
                .Select(static pair => new DueHook(new WebhookHookRef(pair.Key, pair.Value.ProjectId), pair.Value.Version, pair.Value.DueAt, pair.Value.NeedsStoreScan))];
        }
    }

    private void Settle(DueHook due, DateTimeOffset? nextDue, bool served, bool clearStoreScan)
    {
        lock (_inFlightGate)
        {
            if (!_schedule.TryGetValue(due.Hook.WebhookId, out var current))
            {
                return;
            }

            if (served)
            {
                current = current with { Served = ++_servedSequence };
                _schedule[due.Hook.WebhookId] = current;
            }

            if (current.Version != due.Version)
            {
                return;
            }

            if (nextDue is { } next)
            {
                _schedule[due.Hook.WebhookId] = current with
                {
                    DueAt = next,
                    NeedsStoreScan = clearStoreScan ? false : current.NeedsStoreScan,
                };
            }
            else
            {
                _schedule.Remove(due.Hook.WebhookId);
            }
        }
    }

    private DateTimeOffset? NextScheduledAfter(DateTimeOffset now)
    {
        lock (_inFlightGate)
        {
            DateTimeOffset? next = null;
            foreach (var hook in _schedule.Values)
            {
                if (hook.DueAt > now && (next is not { } earliest || hook.DueAt < earliest))
                {
                    next = hook.DueAt;
                }
            }

            return next;
        }
    }

    private void EndFlightAndFollowUp(WebhookDueDelivery delivery, WebhookDeliveryOutcome? outcome)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? again = outcome switch
        {
            WebhookDeliveryRecord record when !WebhookDeliveryStatus.IsOpen(record.Status) => null,
            WebhookDeliveryRecord record when !string.Equals(record.OriginNode, NodeId, StringComparison.Ordinal) => null,
            WebhookDeliveryRecord record when IsLeasedElsewhere(record, now) => Earliest(record.LeaseUntil, now + ReconcileInterval),
            WebhookDeliveryRecord record => record.NextAttemptAt is { } next && next > now ? next : now,
            WebhookLeaseLost => now,
            WebhookNotFound => null,
            WebhookStorageFailure => now + _config.PollInterval,
            null => now + _config.PollInterval,
        };
        var createdAt = delivery.Record?.CreatedAt ?? (outcome is WebhookDeliveryRecord saved ? saved.CreatedAt : now);
        lock (_inFlightGate)
        {
            _inFlight.Remove(delivery.Id);
            _deliveryFlights--;
            Decrement(_inFlightPerHook, delivery.WebhookId);
            Decrement(_inFlightPerProject, delivery.ProjectId);
            RecordEndedLocked(delivery.Id, createdAt);
            if (again is { } dueAt)
            {
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, dueAt, _servedSequence, needsStoreScan: true);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    private static DateTimeOffset Earliest(DateTimeOffset? first, DateTimeOffset second) =>
        first is { } value && value < second ? value : second;

    private async Task ReconcileLoopAsync(CancellationToken stoppingToken)
    {
        Task<bool>? wake = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = _config.PollInterval;
            try
            {
                if (await ReconcileAsync(stoppingToken))
                {
                    wait = ReconcileInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogReconcileLoopFailed(_logger, ex);
            }

            wake ??= _reconcileWakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var completed = await Task.WhenAny(wake, Task.Delay(wait, _time, delayCancellation.Token));
            if (ReferenceEquals(completed, wake))
            {
                wake = null;
                while (_reconcileWakeup.Reader.TryRead(out _))
                {
                }
            }

            await delayCancellation.CancelAsync();
        }
    }

    private async Task<bool> ReconcileAsync(CancellationToken stoppingToken)
    {
        var started = _time.GetTimestamp();
        var hooks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var status in WebhookStore.OpenStatuses)
        {
            string? after = null;
            while (true)
            {
                var listed = await _store.ListOpenHooksAsync(NodeId, status, after, ReconcilePageSize, stoppingToken);
                var page = listed switch
                {
                    IReadOnlyList<WebhookDueDelivery> found => found,
                    WebhookStorageFailure failure => LogDueFailure(failure),
                };
                if (page is null)
                {
                    return false;
                }

                ScheduleOpen(page);
                hooks.UnionWith(page.Select(static open => open.WebhookId));
                if (page.Count < ReconcilePageSize)
                {
                    break;
                }

                after = page[^1].WebhookId;
            }
        }

        var elapsedMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        LogReconciled(_logger, hooks.Count, elapsedMs);
        return true;
    }

    private void ScheduleOpen(IReadOnlyList<WebhookDueDelivery> open)
    {
        if (open.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        lock (_inFlightGate)
        {
            foreach (var delivery in open)
            {
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt ?? now, FoundOpen, needsStoreScan: true);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    private int FreeDeliverySlots()
    {
        lock (_inFlightGate)
        {
            return Math.Max(0, _config.MaxConcurrency - _deliveryFlights);
        }
    }

    private (int Slots, int HookFlights) SlotsFor(WebhookHookRef hook, DateTimeOffset now)
    {
        lock (_inFlightGate)
        {
            var global = _config.MaxConcurrency - _deliveryFlights;
            if (global <= 0)
            {
                return (-1, 0);
            }

            var hookFlights = _inFlightPerHook.GetValueOrDefault(hook.WebhookId);
            if (IsBreakerOpen(hook.WebhookId, now))
            {
                return (0, hookFlights);
            }

            var perHook = MaxPerWebhookConcurrency - hookFlights;
            var perProject = MaxPerProjectConcurrency - _inFlightPerProject.GetValueOrDefault(hook.ProjectId);
            return (Math.Max(0, Math.Min(global, Math.Min(perHook, perProject))), hookFlights);
        }
    }

    private FlightBeginResult TryBeginFlight(WebhookDueDelivery candidate, DateTimeOffset now, long queryStartSeq, out WebhookDueDelivery delivery)
    {
        delivery = candidate;
        lock (_inFlightGate)
        {
            if (_inFlight.Contains(candidate.Id))
            {
                return FlightBeginResult.AlreadyHandled;
            }

            if (_endFlightSeq != queryStartSeq)
            {
                if (_endedAtSeq.TryGetValue(candidate.Id, out var endedSeq) && endedSeq > queryStartSeq)
                {
                    return FlightBeginResult.AlreadyHandled;
                }

                if (_endedHistoryFloor > queryStartSeq)
                {
                    delivery = candidate with { Record = null };
                }
            }

            return TryBeginFlightLocked(delivery, now)
                ? FlightBeginResult.Started
                : FlightBeginResult.CapacityOrBreaker;
        }
    }

    private bool TryBeginFlightLocked(WebhookDueDelivery delivery, DateTimeOffset now)
    {
        var hookFlights = _inFlightPerHook.GetValueOrDefault(delivery.WebhookId);
        var projectFlights = _inFlightPerProject.GetValueOrDefault(delivery.ProjectId);
        if (_deliveryFlights >= _config.MaxConcurrency
            || hookFlights >= MaxPerWebhookConcurrency
            || projectFlights >= MaxPerProjectConcurrency
            || IsBreakerOpen(delivery.WebhookId, now)
            || !_inFlight.Add(delivery.Id))
        {
            return false;
        }

        _deliveryFlights++;
        _inFlightPerHook[delivery.WebhookId] = hookFlights + 1;
        _inFlightPerProject[delivery.ProjectId] = projectFlights + 1;
        return true;
    }

    private static void Decrement(Dictionary<string, int> counters, string key)
    {
        var current = counters.GetValueOrDefault(key);
        if (current <= 1)
        {
            counters.Remove(key);
        }
        else
        {
            counters[key] = current - 1;
        }
    }

    private IReadOnlyList<WebhookDueDelivery>? LogDueFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return null;
    }

    private int LogAdoptFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return 0;
    }
}

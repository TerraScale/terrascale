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

    private long _picks;

    private readonly record struct ScheduledHook(string ProjectId, DateTimeOffset DueAt, long Version, long Served);

    private readonly record struct DueHook(WebhookHookRef Hook, long Version, DateTimeOffset DueAt);

    public void Schedule(IEnumerable<NewWebhookDelivery> deliveries)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        lock (_inFlightGate)
        {
            foreach (var delivery in deliveries)
            {
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt, FreshEvents);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void Schedule(string webhookId, string projectId, DateTimeOffset dueAt)
    {
        lock (_inFlightGate)
        {
            ScheduleLocked(webhookId, projectId, dueAt, _servedSequence);
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void ScheduleLocked(string webhookId, string projectId, DateTimeOffset dueAt, long served)
    {
        var version = ++_scheduleVersion;
        _schedule[webhookId] = _schedule.TryGetValue(webhookId, out var current)
            ? current with { DueAt = current.DueAt < dueAt ? current.DueAt : dueAt, Version = version, Served = served == FreshEvents ? FreshEvents : current.Served }
            : new ScheduledHook(projectId, dueAt, version, served);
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
            var limit = slots + hookFlights;
            var listed = await _store.ListOpenForHookAsync(due.Hook, NodeId, limit, heldBy, stoppingToken);
            var open = listed switch
            {
                IReadOnlyList<WebhookDueDelivery> rows => rows,
                WebhookStorageFailure failure => LogDueFailure(failure),
            };
            if (open is null)
            {
                Settle(due, now + _config.PollInterval, false);
                continue;
            }

            DateTimeOffset? later = null;
            var blocked = false;
            foreach (var delivery in open)
            {
                if (delivery.NextAttemptAt is { } next && next > now)
                {
                    later = next;
                    break;
                }

                if (HeldForSettle(delivery.NextAttemptAt, _time.GetUtcNow()))
                {
                    continue;
                }

                if (TryBeginFlight(delivery, now))
                {
                    var token = _deliveryCancellation.Token;
                    Track(Task.Run(() => RunAsync(delivery, token), CancellationToken.None));
                }
                else
                {
                    blocked |= !IsInFlight(delivery.Id);
                }
            }

            Settle(due, blocked || (later is null && open.Count >= limit) ? now : later, true);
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
                .Select(static pair => new DueHook(new WebhookHookRef(pair.Key, pair.Value.ProjectId), pair.Value.Version, pair.Value.DueAt))];
        }
    }

    private void Settle(DueHook due, DateTimeOffset? nextDue, bool served)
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
                _schedule[due.Hook.WebhookId] = current with { DueAt = next };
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

    private bool IsInFlight(string deliveryId)
    {
        lock (_inFlightGate)
        {
            return _inFlight.Contains(deliveryId);
        }
    }

    private void FollowUp(WebhookDueDelivery delivery, WebhookDeliveryOutcome? outcome)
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
        if (again is { } dueAt)
        {
            Schedule(delivery.WebhookId, delivery.ProjectId, dueAt);
        }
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
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt ?? now, FoundOpen);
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

    private bool TryBeginFlight(WebhookDueDelivery delivery, DateTimeOffset now)
    {
        lock (_inFlightGate)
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
    }

    private void EndFlight(WebhookDueDelivery delivery)
    {
        lock (_inFlightGate)
        {
            _inFlight.Remove(delivery.Id);
            _deliveryFlights--;
            Decrement(_inFlightPerHook, delivery.WebhookId);
            Decrement(_inFlightPerProject, delivery.ProjectId);
        }

        _wakeup.Writer.TryWrite(true);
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

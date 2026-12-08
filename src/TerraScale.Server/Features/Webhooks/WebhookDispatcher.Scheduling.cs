namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher
{
    public const int MaxAdoptBatchesPerPass = 20;

    public static readonly TimeSpan AdoptionInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan AdoptionGrace = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);

    public const int ReconcilePageSize = 200;

    private readonly Dictionary<string, ScheduledHook> _schedule = new(StringComparer.Ordinal);

    private long _scheduleVersion;

    private bool _ownerLeasesStamped;

    private bool _ownerLeasesMoved;

    private readonly record struct ScheduledHook(string ProjectId, DateTimeOffset DueAt, long Version);

    private readonly record struct DueHook(WebhookHookRef Hook, long Version);

    public void Schedule(IEnumerable<NewWebhookDelivery> deliveries)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        lock (_inFlightGate)
        {
            foreach (var delivery in deliveries)
            {
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt);
            }
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void Schedule(string webhookId, string projectId, DateTimeOffset dueAt)
    {
        lock (_inFlightGate)
        {
            ScheduleLocked(webhookId, projectId, dueAt);
        }

        _wakeup.Writer.TryWrite(true);
    }

    private void ScheduleLocked(string webhookId, string projectId, DateTimeOffset dueAt)
    {
        var version = ++_scheduleVersion;
        _schedule[webhookId] = _schedule.TryGetValue(webhookId, out var current) && current.DueAt < dueAt
            ? current with { Version = version }
            : new ScheduledHook(projectId, dueAt, version);
    }

    private void Reconcile() => _reconcileWakeup.Writer.TryWrite(true);

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        if (FreeDeliverySlots() == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var due in DueHooks(now))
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

            var limit = slots + hookFlights;
            var listed = await _store.ListOpenForHookAsync(due.Hook, NodeId, limit, stoppingToken);
            var open = listed switch
            {
                IReadOnlyList<WebhookDueDelivery> rows => rows,
                WebhookStorageFailure failure => LogDueFailure(failure),
            };
            if (open is null)
            {
                Settle(due, now + _config.PollInterval);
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

            Settle(due, blocked || (later is null && open.Count >= limit) ? now : later);
        }
    }

    private DueHook[] DueHooks(DateTimeOffset now)
    {
        lock (_inFlightGate)
        {
            return [.. _schedule
                .Where(pair => pair.Value.DueAt <= now)
                .OrderBy(static pair => pair.Value.DueAt)
                .Select(static pair => new DueHook(new WebhookHookRef(pair.Key, pair.Value.ProjectId), pair.Value.Version))];
        }
    }

    private void Settle(DueHook due, DateTimeOffset? nextDue)
    {
        lock (_inFlightGate)
        {
            if (!_schedule.TryGetValue(due.Hook.WebhookId, out var current) || current.Version != due.Version)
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
                LogPumpFailed(_logger, ex);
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
                ScheduleLocked(delivery.WebhookId, delivery.ProjectId, delivery.NextAttemptAt ?? now);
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

    private async Task<bool> StampOwnerLeasesOnceAsync(CancellationToken cancellationToken)
    {
        while (!_ownerLeasesStamped)
        {
            var stamped = await _store.StampOwnerLeasesAsync(NodeId, cancellationToken);
            var (count, failed) = stamped switch
            {
                int moved => (moved, false),
                WebhookStorageFailure failure => (LogAdoptFailure(failure), true),
            };
            if (failed)
            {
                return false;
            }

            _ownerLeasesMoved |= count > 0;
            _ownerLeasesStamped = count < WebhookStore.MaxDeliveriesPerTransaction;
        }

        if (_ownerLeasesMoved)
        {
            _ownerLeasesMoved = false;
            Reconcile();
        }

        return true;
    }

    private async Task AdoptIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextAdoptAt)
        {
            return;
        }

        _nextAdoptAt = now + AdoptionInterval;
        if (!IsAdoptionSuccessor())
        {
            return;
        }

        var cutoff = now - AdoptionGrace;
        var listed = await _store.ListOpenOriginsAsync(cutoff, cancellationToken);
        var origins = listed switch
        {
            IReadOnlyList<string> found => found,
            WebhookStorageFailure failure => LogOriginsFailure(failure),
        };
        foreach (var origin in origins)
        {
            if (string.Equals(origin, NodeId, StringComparison.Ordinal) || _discovery?.Find(origin) is not null)
            {
                continue;
            }

            await AdoptFromAsync(origin, cutoff, cancellationToken);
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
            LogAdopted(_logger, total, origin);
            Reconcile();
        }
    }

    private bool IsAdoptionSuccessor()
    {
        foreach (var peer in _discovery?.GetPeers() ?? [])
        {
            if (string.CompareOrdinal(peer.Node, NodeId) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private string[] LogOriginsFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
    }

    private int LogAdoptFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return 0;
    }
}

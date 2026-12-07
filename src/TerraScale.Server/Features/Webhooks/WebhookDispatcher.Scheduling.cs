namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher
{
    public const int MaxAdoptBatchesPerPass = 20;

    public static readonly TimeSpan AdoptionInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan AdoptionGrace = TimeSpan.FromMinutes(10);

    private List<WebhookDueHook> _dueHooks = [];

    private bool _ownerLeasesStamped;

    private DateTimeOffset _dueListedAt = DateTimeOffset.MinValue;

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        if (FreeDeliverySlots() == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (Interlocked.Exchange(ref _refreshDue, 0) == 1 || now - _dueListedAt >= _config.PollInterval)
        {
            var listed = await _store.ListDueHooksAsync(NodeId, now, stoppingToken);
            var refreshed = listed switch
            {
                IReadOnlyList<WebhookDueHook> due => Refreshed(due, now),
                WebhookStorageFailure failure => LogRefreshFailure(failure),
            };
            if (!refreshed)
            {
                return;
            }
        }

        var exhausted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hook in _dueHooks)
        {
            var (slots, hookFlights) = SlotsFor(hook, now);
            if (slots < 0)
            {
                break;
            }

            if (slots == 0)
            {
                continue;
            }

            var listed = await _store.ListDueForHookAsync(hook, NodeId, now, slots + hookFlights, stoppingToken);
            var deliveries = listed switch
            {
                IReadOnlyList<WebhookDueDelivery> due => due,
                WebhookStorageFailure failure => LogDueFailure(failure),
            };
            if (deliveries.Count < slots + hookFlights)
            {
                exhausted.Add(hook.WebhookId);
            }

            foreach (var delivery in deliveries)
            {
                if (TryBeginFlight(delivery, now))
                {
                    var token = _deliveryCancellation.Token;
                    Track(Task.Run(() => RunAsync(delivery, token), CancellationToken.None));
                }
            }
        }

        if (exhausted.Count > 0)
        {
            _dueHooks.RemoveAll(hook => exhausted.Contains(hook.WebhookId));
        }
    }

    private bool Refreshed(IReadOnlyList<WebhookDueHook> due, DateTimeOffset now)
    {
        _dueHooks = [.. due];
        _dueListedAt = now;
        return true;
    }

    private bool LogRefreshFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return false;
    }

    private int FreeDeliverySlots()
    {
        lock (_inFlightGate)
        {
            return Math.Max(0, _config.MaxConcurrency - _deliveryFlights);
        }
    }

    private (int Slots, int HookFlights) SlotsFor(WebhookDueHook hook, DateTimeOffset now)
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

    private WebhookDueDelivery[] LogDueFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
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

            _ownerLeasesStamped = count < WebhookStore.MaxDeliveriesPerTransaction;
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
            Nudge();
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

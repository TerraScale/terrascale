using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static List<DatabaseReplicationSummary> OrderDatabases(IReadOnlyList<DatabaseReplicationSummary> databases)
    {
        var ordered = new List<DatabaseReplicationSummary>(databases.Count);
        var stores = PlatformReplication.Stores;
        for (var s = 0; s < stores.Count; s++)
        {
            for (var i = 0; i < databases.Count; i++)
            {
                if (databases[i].DatabaseKey == stores[s])
                {
                    ordered.Add(databases[i]);
                }
            }
        }

        var tenants = new List<DatabaseReplicationSummary>(databases.Count);
        for (var i = 0; i < databases.Count; i++)
        {
            if (IsTenantKey(databases[i].DatabaseKey))
            {
                tenants.Add(databases[i]);
            }
        }

        tenants.Sort(static (a, b) => string.CompareOrdinal(a.DatabaseKey, b.DatabaseKey));
        ordered.AddRange(tenants);
        return ordered;
    }

    private PulseSlot RegisterPulse(string databaseKey)
    {
        lock (_gate)
        {
            if (!_pulses.TryGetValue(databaseKey, out var pulse))
            {
                pulse = new PulseSlot();
                _pulses[databaseKey] = pulse;
            }

            pulse.Waiters++;
            return pulse;
        }
    }

    private void ReleasePulse(string databaseKey, PulseSlot pulse)
    {
        lock (_gate)
        {
            pulse.Waiters--;
            if (pulse.Waiters <= 0 && _pulses.TryGetValue(databaseKey, out var current) && ReferenceEquals(current, pulse))
            {
                _pulses.Remove(databaseKey);
            }
        }
    }

    private void Pulse(string databaseKey)
    {
        PulseSlot? pulse;
        lock (_gate)
        {
            _pulses.Remove(databaseKey, out pulse);
        }

        pulse?.Completion.TrySetResult();
        PulseSharedPlatformWaiters(databaseKey);
    }

    private void ForgetPushCursors(List<string> databaseKeys)
    {
        if (databaseKeys.Count == 0)
        {
            return;
        }

        lock (_pushedLock)
        {
            for (var i = 0; i < databaseKeys.Count; i++)
            {
                _lastPushedSeq.Remove(databaseKeys[i]);
            }
        }

        ForgetStaleEpochDrops(databaseKeys);
    }

    private sealed class PulseSlot
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => Completion.Task;

        public int Waiters { get; set; }
    }

    private static string Describe(PeerRejected rejected) =>
        rejected.StatusCode == 0 ? rejected.Reason : $"HTTP {rejected.StatusCode}: {rejected.Reason}";
}

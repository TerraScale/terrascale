namespace TerraScale.Engine.Storage;

public sealed partial class HotDatabaseCache
{
    internal void CloseLeastUsed(int max, long unusedSince, Func<string, bool> keep, List<DbLeaseSlot> evicted)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var before = evicted.Count;
        lock (_lock)
        {
            for (var node = _lru.Last; node is not null && evicted.Count - before < max;)
            {
                var previous = node.Previous;
                if (node.Value.LastAccessTimestamp < unusedSince && !keep(node.Value.DatabaseKey))
                {
                    TryCloseLocked(node.Value, evicted);
                }

                node = previous;
            }

            Volatile.Write(ref _lruHead, _lru.First?.Value);
        }

        UnpinClosed(evicted, before);
    }

    private void TryCloseLocked(DbLeaseSlot slot, List<DbLeaseSlot> evicted)
    {
        if (slot.Node is not { } node
            || slot.State != HotState.Hot
            || slot.IsGroupLeaderActive
            || !slot.GroupWrites.IsEmpty
            || !slot.TryTransitionToEvicting())
        {
            return;
        }

        _lru.Remove(node);
        slot.Node = null;
        _slots.TryRemove(slot.DatabaseKey, out _);
        slot.State = HotState.Unknown;
        RecordColdWriteEpoch(slot);
        ClearLastSlot(slot);
        slot.ForgetTransientState();
        evicted.Add(slot);
        Interlocked.Increment(ref _evictions);
    }

    private void UnpinClosed(List<DbLeaseSlot> evicted, int before)
    {
        if (Volatile.Read(ref _gates) is { } gates)
        {
            UnpinEvicted(gates, evicted, before);
        }
    }
}

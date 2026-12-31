namespace TerraScale.Hosting;

internal enum InstanceSlotState
{
    Starting,
    Busy,
    Idle,
    Standby,
    Stopping,
    Disposed,
}

internal sealed class InstanceSlot(
    AppInstanceGroup group,
    string id,
    AppTenant? tenant,
    string? guestKey,
    AffinityLaneKey? laneKey)
{
    private int _stopClaimed;

    public AppInstanceGroup Group { get; } = group;

    public string Id { get; } = id;

    public AppTenant? Tenant { get; set; } = tenant;

    public string? TenantId => Tenant?.Id;

    public string? GuestKey { get; set; } = guestKey;

    public AffinityLaneKey? LaneKey { get; set; } = laneKey;

    public IAppInstance? Instance { get; set; }

    public InstanceSlotState State { get; set; } = InstanceSlotState.Starting;

    public bool IdleHinted { get; set; }

    public bool Started { get; set; }

    public long Calls { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset LastUsedAt { get; set; }

    public long ChargedBytes { get; set; }

    private long reportedLinearBytes;

    public void ReportLinearMemory(long bytes)
    {
        if (Group.ReservedHeapBytes > 0)
        {
            Group.Metrics.AdjustMemoryBytes(bytes - reportedLinearBytes);
            reportedLinearBytes = bytes;
        }
    }

    public LinkedListNode<InstanceSlot>? GlobalIdleNode { get; set; }

    public LinkedListNode<InstanceSlot>? GroupIdleNode { get; set; }

    public LinkedListNode<InstanceSlot>? AppIdleNode { get; set; }

    public LinkedListNode<InstanceSlot>? ProjectIdleNode { get; set; }

    public LinkedListNode<InstanceSlot>? BucketNode { get; set; }

    public LinkedListNode<InstanceSlot>? StandbyNode { get; set; }

    public bool TryClaimStop() => Interlocked.Exchange(ref _stopClaimed, 1) == 0;
}

internal sealed class KeyLane(AffinityLaneKey key)
{
    public AffinityLaneKey Key { get; } = key;

    public InstanceSlot? Slot { get; set; }

    public LinkedList<SlotWaiter> Waiters { get; } = new();

    public bool IsEmpty => Slot is null && Waiters.Count == 0;
}

internal readonly record struct WaiterGrantedSlot(InstanceSlot Slot);
internal readonly record struct WaiterRetry;
internal readonly record struct WaiterRejected(HostingError Error);
internal readonly union WaiterOutcome(WaiterGrantedSlot, WaiterRetry, WaiterRejected);

internal sealed class SlotWaiter(AppInstanceGroup group, KeyLane? lane, string? tenantId)
{
    private readonly TaskCompletionSource<WaiterOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AppInstanceGroup Group { get; } = group;

    public KeyLane? Lane { get; } = lane;

    public string? TenantId { get; } = tenantId;

    public LinkedListNode<SlotWaiter>? Node { get; set; }

    public Task<WaiterOutcome> Task => _completion.Task;

    public bool TryComplete(WaiterOutcome outcome) => _completion.TrySetResult(outcome);

    public bool TryCancel(CancellationToken token) => _completion.TrySetCanceled(token);
}

internal struct StartBackoffState
{
    public int ConsecutiveFailures;
    public DateTimeOffset BackoffUntil;
}

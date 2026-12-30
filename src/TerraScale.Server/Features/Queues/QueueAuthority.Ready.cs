namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _readySignaled;

    private readonly record struct OwnerLookup(string? Owner, bool Absent);

    internal async Task WaitReadyAsync(CancellationToken cancellationToken) =>
        await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    private void TrySignalReady()
    {
        if (Volatile.Read(ref _readySignaled) != 0 || Volatile.Read(ref _stopping) != 0) { return; }
        if (_nats is null)
        {
            if (_discovery.IsConfigured) { return; }
        }
        else if (!_replication.IsQueueNodeReady
            || !TakesQueues
            || Volatile.Read(ref _watchSynced) == 0
            || !HasCommitLease(out _))
        {
            return;
        }
        if (Interlocked.Exchange(ref _readySignaled, 1) != 0) { return; }
        _ready.TrySetResult();
    }
}

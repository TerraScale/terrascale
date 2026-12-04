using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public sealed class StorageReservation(long bytes) : IDisposable
{
    public long Bytes { get; } = bytes;

    public void Dispose()
    {
    }
}

public readonly union StorageReservationOutcome(StorageReservation, PlanLimitExceeded, BillingStorageError);

public sealed partial class BillingStore
{
    private readonly KeyedGatePool _quotaGates = new();

    public ValueTask<GateLease> AcquireOwnerQuotaGateAsync(string ownerId, CancellationToken cancellationToken) =>
        _quotaGates.AcquireAsync(ownerId, cancellationToken);

    public async ValueTask<StorageReservationOutcome> ReserveStorageAsync(
        string ownerId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        var quota = await CheckStorageQuotaAsync(ownerId, cancellationToken);
        return quota switch
        {
            QuotaAvailable available when available.Used - releasedBytes + bytes > available.Limit =>
                new PlanLimitExceeded(available.Resource, available.PlanSlug, available.Limit, available.Used),
            QuotaAvailable => new StorageReservation(bytes),
            PlanLimitExceeded exceeded => exceeded,
            BillingStorageError s => s,
        };
    }

    public ValueTask<int> CompactBillingEventsAsync(DateTimeOffset olderThan, CancellationToken cancellationToken) =>
        ValueTask.FromResult(0);
}

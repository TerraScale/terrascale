using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public sealed class StorageReservation : IDisposable
{
    private Action? _release;

    public StorageReservation(long bytes)
        : this(bytes, null)
    {
    }

    internal StorageReservation(long bytes, Action? release)
    {
        Bytes = bytes;
        _release = release;
    }

    public long Bytes { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

public readonly union StorageReservationOutcome(StorageReservation, PlanLimitExceeded, BillingStorageError);

public sealed partial class BillingStore : IDisposable
{
    private readonly KeyedGatePool _quotaGates = new();
    private readonly KeyedGatePool _storageGates = new();
    private readonly KeyedGatePool _customerGates = new();
    private readonly KeyedGatePool _webhookGates = new();
    private readonly KeyedGatePool _accountGates = new();
    private readonly Lock _reservationLock = new();
    private readonly Dictionary<string, long> _reservedBytes = new(StringComparer.Ordinal);

    public void Dispose()
    {
        _quotaGates.Dispose();
        _storageGates.Dispose();
        _customerGates.Dispose();
        _webhookGates.Dispose();
        _accountGates.Dispose();
    }

    public ValueTask<GateLease> AcquireOwnerQuotaGateAsync(string ownerId, CancellationToken cancellationToken) =>
        _quotaGates.AcquireAsync(ownerId, cancellationToken);

    public ValueTask<GateLease> AcquireCustomerGateAsync(string userId, CancellationToken cancellationToken) =>
        _customerGates.AcquireAsync(userId, cancellationToken);

    public long ReservedBytes(string ownerId)
    {
        lock (_reservationLock)
        {
            return _reservedBytes.GetValueOrDefault(ownerId);
        }
    }

    public async ValueTask<StorageReservationOutcome> ReserveStorageAsync(
        string ownerId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        if (bytes < 0 || releasedBytes < 0)
        {
            return new BillingStorageError("Storage reservations must not be negative.");
        }

        await using var lease = await _storageGates.AcquireAsync(ownerId, cancellationToken);
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Reserve(ownerId, info, bytes, releasedBytes, await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private StorageReservationOutcome Reserve(string ownerId, PlanInfo plan, long bytes, long releasedBytes, StorageSumOutcome storage) =>
        storage switch
        {
            StorageBreakdownBytes used => Reserve(ownerId, plan, bytes, releasedBytes, used.Total),
            BillingStorageError s => s,
        };

    private StorageReservationOutcome Reserve(string ownerId, PlanInfo plan, long bytes, long releasedBytes, long usedBytes)
    {
        lock (_reservationLock)
        {
            var reserved = _reservedBytes.GetValueOrDefault(ownerId);
            var inUse = usedBytes + reserved;
            var projected = Math.Max(0L, inUse - releasedBytes) + bytes;
            if (projected > plan.Limits.MaxStorageBytes)
            {
                return new PlanLimitExceeded(StorageResource, plan.Slug, plan.Limits.MaxStorageBytes, inUse);
            }

            _reservedBytes[ownerId] = reserved + bytes;
        }

        return new StorageReservation(bytes, () => Release(ownerId, bytes));
    }

    private void Release(string ownerId, long bytes)
    {
        lock (_reservationLock)
        {
            var remaining = _reservedBytes.GetValueOrDefault(ownerId) - bytes;
            if (remaining > 0)
            {
                _reservedBytes[ownerId] = remaining;
            }
            else
            {
                _reservedBytes.Remove(ownerId);
            }
        }
    }
}

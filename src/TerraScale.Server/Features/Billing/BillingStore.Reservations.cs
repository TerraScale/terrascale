using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public sealed class StorageReservation : IDisposable
{
    private BillingStore? _store;
    private readonly string? _ownerId;

    public StorageReservation(long bytes)
    {
        Bytes = bytes;
    }

    internal StorageReservation(BillingStore store, string ownerId, long bytes)
    {
        _store = store;
        _ownerId = ownerId;
        Bytes = bytes;
    }

    public long Bytes { get; }

    public void Dispose()
    {
        var store = Interlocked.Exchange(ref _store, null);
        if (store is not null && _ownerId is not null)
        {
            store.Release(_ownerId, Bytes);
        }
    }
}

public readonly record struct UploadStorageReservation(
    StorageReservation Reservation,
    string Resource,
    string PlanSlug,
    long Limit,
    long Used);

public readonly union StorageReservationOutcome(StorageReservation, PlanLimitExceeded, BillingStorageError);

public readonly union UploadStorageReservationOutcome(UploadStorageReservation, PlanLimitExceeded, BillingStorageError);

public sealed partial class BillingStore : IDisposable
{
    private readonly KeyedGatePool _quotaGates = new();
    private readonly KeyedGatePool _storageGates = new();
    private readonly KeyedGatePool _customerGates = new();
    private readonly KeyedGatePool _accountGates = new();
    private readonly Lock _reservationLock = new();
    private readonly Dictionary<string, long> _reservedBytes = new(StringComparer.Ordinal);

    public void Dispose()
    {
        _cache.Dispose();
        _requestQuotaMissGates.Dispose();
        _storageQuotaMissGates.Dispose();
        _quotaGates.Dispose();
        _storageGates.Dispose();
        _customerGates.Dispose();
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

    public ValueTask<StorageReservationOutcome> ReserveStorageAsync(
        string ownerId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        if (bytes < 0 || releasedBytes < 0)
        {
            return ValueTask.FromResult<StorageReservationOutcome>(new BillingStorageError("Storage reservations must not be negative."));
        }

        if (TryReserveStorageFast(ownerId, bytes, releasedBytes, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }

        return ReserveStorageSlowAsync(ownerId, bytes, releasedBytes, cancellationToken);
    }

    public ValueTask<UploadStorageReservationOutcome> ReserveUploadStorageAsync(
        string ownerId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        if (declaredBytes is < 0 || releasedBytes < 0 || maxObjectBytes < 0 || chunkSliceBytes < 0)
        {
            return ValueTask.FromResult<UploadStorageReservationOutcome>(new BillingStorageError("Storage reservations must not be negative."));
        }

        if (TryReserveUploadFast(ownerId, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }

        return ReserveUploadStorageSlowAsync(ownerId, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, cancellationToken);
    }

    private bool TryReserveStorageFast(
        string ownerId,
        long bytes,
        long releasedBytes,
        out StorageReservationOutcome outcome)
    {
        if (_cache.FindAccount(ownerId, out _) is not { Effective: { } plan }
            || !_cache.TryGetOwnerStorage(ownerId, out var ownerStorage))
        {
            outcome = default;
            return false;
        }

        lock (_reservationLock)
        {
            if (!fileCatalog.TryGetCachedProjectsBytes(ownerStorage.ProjectIds, out var objectBytes))
            {
                outcome = default;
                return false;
            }

            var usedBytes = objectBytes + ownerStorage.DatabaseBytes + ownerStorage.BackupBytes;
            outcome = ReserveLocked(ownerId, plan, bytes, releasedBytes, usedBytes);
            return true;
        }
    }

    private bool TryReserveUploadFast(
        string ownerId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        out UploadStorageReservationOutcome outcome)
    {
        if (_cache.FindAccount(ownerId, out _) is not { Effective: { } plan }
            || !_cache.TryGetOwnerStorage(ownerId, out var ownerStorage))
        {
            outcome = default;
            return false;
        }

        lock (_reservationLock)
        {
            if (!fileCatalog.TryGetCachedProjectsBytes(ownerStorage.ProjectIds, out var objectBytes))
            {
                outcome = default;
                return false;
            }

            var usedBytes = objectBytes + ownerStorage.DatabaseBytes + ownerStorage.BackupBytes;
            outcome = ReserveForUploadLocked(ownerId, plan, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, usedBytes);
            return true;
        }
    }

    private async ValueTask<StorageReservationOutcome> ReserveStorageSlowAsync(
        string ownerId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        await using var lease = await _storageGates.AcquireAsync(ownerId, cancellationToken);
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Reserve(ownerId, info, bytes, releasedBytes, await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<UploadStorageReservationOutcome> ReserveUploadStorageSlowAsync(
        string ownerId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        await using var lease = await _storageGates.AcquireAsync(ownerId, cancellationToken);
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => ReserveForUpload(
                ownerId,
                info,
                declaredBytes,
                maxObjectBytes,
                chunkSliceBytes,
                releasedBytes,
                await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private UploadStorageReservationOutcome ReserveForUpload(
        string ownerId,
        PlanInfo plan,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        StorageSumOutcome storage) =>
        storage switch
        {
            StorageBreakdownBytes used => ReserveForUpload(ownerId, plan, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, used.Total),
            BillingStorageError s => s,
        };

    private UploadStorageReservationOutcome ReserveForUpload(
        string ownerId,
        PlanInfo plan,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        long usedBytes)
    {
        lock (_reservationLock)
        {
            return ReserveForUploadLocked(ownerId, plan, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, usedBytes);
        }
    }

    private UploadStorageReservationOutcome ReserveForUploadLocked(
        string ownerId,
        PlanInfo plan,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        long usedBytes)
    {
        var reserved = _reservedBytes.GetValueOrDefault(ownerId);
        var inUse = usedBytes + reserved;
        var effectiveUsed = Math.Max(0L, inUse - releasedBytes);
        var remaining = Math.Max(0L, plan.Limits.MaxStorageBytes - effectiveUsed);
        if (declaredBytes is { } declared && declared > remaining)
        {
            return new PlanLimitExceeded(StorageResource, plan.Slug, plan.Limits.MaxStorageBytes, inUse + declared);
        }

        var reserveBytes = declaredBytes ?? Math.Min(remaining, Math.Min(maxObjectBytes, chunkSliceBytes));
        var projected = effectiveUsed + reserveBytes;
        if (projected > plan.Limits.MaxStorageBytes)
        {
            return new PlanLimitExceeded(StorageResource, plan.Slug, plan.Limits.MaxStorageBytes, inUse);
        }

        _reservedBytes[ownerId] = reserved + reserveBytes;
        var reservation = new StorageReservation(this, ownerId, reserveBytes);
        return new UploadStorageReservation(reservation, StorageResource, plan.Slug, plan.Limits.MaxStorageBytes, inUse);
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
            return ReserveLocked(ownerId, plan, bytes, releasedBytes, usedBytes);
        }
    }

    private StorageReservationOutcome ReserveLocked(string ownerId, PlanInfo plan, long bytes, long releasedBytes, long usedBytes)
    {
        var reserved = _reservedBytes.GetValueOrDefault(ownerId);
        var inUse = usedBytes + reserved;
        var projected = Math.Max(0L, inUse - releasedBytes) + bytes;
        if (projected > plan.Limits.MaxStorageBytes)
        {
            return new PlanLimitExceeded(StorageResource, plan.Slug, plan.Limits.MaxStorageBytes, inUse);
        }

        _reservedBytes[ownerId] = reserved + bytes;
        return new StorageReservation(this, ownerId, bytes);
    }

    internal void Release(string ownerId, long bytes)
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

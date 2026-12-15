using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public sealed class StorageReservation : IDisposable
{
    private BillingStore? _store;
    private readonly string _ownerId;

    internal StorageReservation(BillingStore store, string ownerId, long bytes, long replacementBytes)
    {
        _store = store;
        _ownerId = ownerId;
        Bytes = bytes;
        ReplacementBytes = replacementBytes;
    }

    public long Bytes { get; }

    internal long ReplacementBytes { get; }

    public void Dispose()
    {
        var store = Interlocked.Exchange(ref _store, null);
        if (store is not null)
        {
            store.Release(_ownerId, Bytes - ReplacementBytes);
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
    private readonly HashSet<string> _pendingStorageReads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _reservedBytes = new(StringComparer.Ordinal);

    public void Dispose()
    {
        _cache.Dispose();
        _budgetGates.Dispose();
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

    public async ValueTask<StorageReservationOutcome> ReserveStorageAsync(
        string ownerId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        var outcome = await ReserveUploadStorageAsync(ownerId, bytes, bytes, bytes, releasedBytes, cancellationToken);
        return outcome switch
        {
            UploadStorageReservation granted => granted.Reservation,
            PlanLimitExceeded exceeded => exceeded,
            BillingStorageError error => error,
        };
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

    private bool TryReserveUploadFast(
        string ownerId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        out UploadStorageReservationOutcome outcome)
    {
        if (_cache.FindAccount(ownerId, out _) is not { Effective: { } plan } account
            || !_cache.TryGetOwnerStorage(ownerId, out var ownerStorage))
        {
            outcome = default;
            return false;
        }

        var limit = plan.Limits.MaxStorageBytes;
        if (StorageRate(plan, account.Subscription) > 0)
        {
            if (!_cache.TryGetStorageQuota(ownerId, out var cachedQuota) || cachedQuota is not QuotaAvailable { Resource: StorageResource } available)
            {
                outcome = default;
                return false;
            }

            limit = available.Limit;
        }

        lock (_reservationLock)
        {
            if (!fileCatalog.TryGetCachedProjectsBytes(ownerStorage.ProjectIds, out var objectBytes))
            {
                outcome = default;
                return false;
            }

            var usedBytes = objectBytes + ownerStorage.DatabaseBytes + ownerStorage.BackupBytes;
            outcome = ReserveForUploadLocked(ownerId, plan, limit, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, usedBytes);
            return true;
        }
    }

    private async ValueTask<UploadStorageReservationOutcome> ReserveUploadStorageSlowAsync(
        string ownerId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        var billing = await ReadAccountBillingAsync(ownerId, cancellationToken);
        if (billing is not AccountBilling account)
        {
            return billing is BillingNotFound nf ? new BillingStorageError(nf.Message)
                : billing is BillingStorageError s ? s : new BillingStorageError("Account billing unavailable.");
        }

        var info = account.Effective;
        var limit = await StorageLimitAsync(ownerId, info, account.Subscription, cancellationToken);
        return await WithMeasuredStorageAsync<UploadStorageReservationOutcome>(
            ownerId,
            storage => (storage, limit) switch
            {
                (StorageBreakdownBytes used, long cap) =>
                    ReserveForUploadLocked(ownerId, info, cap, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, used.Total),
                (StorageBreakdownBytes used, BillingStorageError unconfirmed) =>
                    ReserveForUploadLocked(ownerId, info, info.Limits.MaxStorageBytes, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, used.Total) switch
                    {
                        UploadStorageReservation granted => granted,
                        PlanLimitExceeded => unconfirmed,
                        BillingStorageError failure => failure,
                    },
                (BillingStorageError s, _) => s,
            },
            cancellationToken);
    }

    private async ValueTask<T> WithMeasuredStorageAsync<T>(
        string ownerId,
        Func<StorageSumOutcome, T> applyLocked,
        CancellationToken cancellationToken)
    {
        await using var lease = await _storageGates.AcquireAsync(ownerId, cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_reservationLock)
                {
                    _pendingStorageReads.Add(ownerId);
                }

                var storage = await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken);
                lock (_reservationLock)
                {
                    if (_pendingStorageReads.Remove(ownerId) || storage is BillingStorageError)
                    {
                        return applyLocked(storage);
                    }
                }
            }
        }
        finally
        {
            lock (_reservationLock)
            {
                _pendingStorageReads.Remove(ownerId);
            }
        }
    }

    private UploadStorageReservationOutcome ReserveForUploadLocked(
        string ownerId,
        PlanInfo plan,
        long limit,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        long usedBytes)
    {
        var reserved = _reservedBytes.GetValueOrDefault(ownerId);
        var inUse = usedBytes + reserved;
        var effectiveUsed = Math.Max(0L, inUse - releasedBytes);
        var remaining = Math.Max(0L, limit - effectiveUsed);
        var reserveBytes = declaredBytes ?? Math.Min(remaining, Math.Min(maxObjectBytes, Math.Max(chunkSliceBytes, releasedBytes)));
        if (effectiveUsed > limit || reserveBytes > remaining)
        {
            return new PlanLimitExceeded(StorageResource, plan.Slug, limit, inUse);
        }

        var replacementBytes = Math.Min(releasedBytes, reserveBytes);
        var growth = reserveBytes - replacementBytes;
        if (growth > 0)
        {
            _reservedBytes[ownerId] = reserved + growth;
            _cache.InvalidateStorageQuota(ownerId);
        }

        var reservation = new StorageReservation(this, ownerId, reserveBytes, replacementBytes);
        return new UploadStorageReservation(reservation, StorageResource, plan.Slug, limit, inUse);
    }

    internal void Release(string ownerId, long bytes)
    {
        lock (_reservationLock)
        {
            _pendingStorageReads.Remove(ownerId);
            _cache.InvalidateStorageQuota(ownerId);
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

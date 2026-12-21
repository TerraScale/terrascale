using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public sealed class StorageReservation : IDisposable
{
    private BillingStore? _store;
    private readonly string _reservationKey;
    private readonly string? _projectId;

    internal StorageReservation(BillingStore? store, string reservationKey, long bytes, long replacementBytes, string? projectId = null)
    {
        _store = store;
        _reservationKey = reservationKey;
        _projectId = projectId;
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
            store.Release(_reservationKey, Bytes - ReplacementBytes, _projectId);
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
    private const int ReservationStripeCount = 64;

    private sealed class ReservationStripe
    {
        public readonly Lock Gate = new();
        public readonly HashSet<string> PendingStorageReads = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> ReservedBytes = new(StringComparer.Ordinal);
    }

    private readonly KeyedGatePool _quotaGates = new();
    private readonly KeyedGatePool _storageGates = new();
    private readonly KeyedGatePool _customerGates = new();
    private readonly KeyedGatePool _accountGates = new();
    private readonly ReservationStripe[] _reservationStripes = CreateReservationStripes();

    private static ReservationStripe[] CreateReservationStripes()
    {
        var stripes = new ReservationStripe[ReservationStripeCount];
        for (var i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new ReservationStripe();
        }

        return stripes;
    }

    private ReservationStripe StripeFor(string ownerId) =>
        _reservationStripes[StringComparer.Ordinal.GetHashCode(ownerId) & (ReservationStripeCount - 1)];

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

    public ValueTask<GateLease> AcquireAccountGateAsync(string userId, CancellationToken cancellationToken) =>
        _accountGates.AcquireAsync(userId, cancellationToken);

    private static string ProjectReservationKey(string projectId) => "project:" + projectId;

    public long ReservedBytes(string ownerId)
    {
        var stripe = StripeFor(ownerId);
        lock (stripe.Gate)
        {
            return stripe.ReservedBytes.GetValueOrDefault(ownerId);
        }
    }

    public long ReservedProjectBytes(string projectId) => ReservedBytes(ProjectReservationKey(projectId));

    public async ValueTask<StorageReservationOutcome> ReserveStorageAsync(
        string ownerId,
        string projectId,
        long bytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        var outcome = await ReserveUploadStorageAsync(ownerId, projectId, bytes, bytes, bytes, releasedBytes, cancellationToken);
        return outcome switch
        {
            UploadStorageReservation granted => granted.Reservation,
            PlanLimitExceeded exceeded => exceeded,
            BillingStorageError error => error,
        };
    }

    public ValueTask<UploadStorageReservationOutcome> ReserveUploadStorageAsync(
        string ownerId,
        string projectId,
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

        if (TryReserveUploadFast(ownerId, projectId, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }

        return ReserveUploadStorageSlowAsync(ownerId, projectId, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, cancellationToken);
    }

    private static UploadStorageReservation UnlimitedUploadReservation(
        string planSlug,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes)
    {
        var reserveBytes = declaredBytes ?? Math.Min(maxObjectBytes, Math.Max(chunkSliceBytes, releasedBytes));
        var replacementBytes = Math.Min(releasedBytes, reserveBytes);
        return new UploadStorageReservation(
            new StorageReservation(null, string.Empty, reserveBytes, replacementBytes),
            StorageResource,
            planSlug,
            long.MaxValue,
            0);
    }

    private bool TryReserveUploadFast(
        string ownerId,
        string projectId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        out UploadStorageReservationOutcome outcome)
    {
        if (TerraScale.Server.Infrastructure.PlatformIdentity.IsPlatformProject(projectId))
        {
            outcome = UnlimitedUploadReservation(PlatformPlanSlug, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes);
            return true;
        }

        if (!_cache.TryGetCachedProjectPlanOverride(projectId, out var overrideGrant))
        {
            outcome = default;
            return false;
        }

        if (overrideGrant is not null)
        {
            if (string.Equals(overrideGrant.PlanSlug, PlatformPlanSlug, StringComparison.Ordinal))
            {
                outcome = UnlimitedUploadReservation(PlatformPlanSlug, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes);
                return true;
            }

            outcome = default;
            return false;
        }

        if (systemStore.TryIsKnownPlatformOwner(ownerId))
        {
            outcome = UnlimitedUploadReservation(PlatformPlanSlug, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes);
            return true;
        }

        if (_cache.FindAccount(ownerId) is not { Effective: { } plan } account
            || !_cache.TryGetOwnerStorage(ownerId, out var ownerStorage))
        {
            outcome = default;
            return false;
        }

        if (plan.Limits.MaxStorageBytes <= 0)
        {
            outcome = UnlimitedUploadReservation(plan.Slug, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes);
            return true;
        }

        var limit = plan.Limits.MaxStorageBytes;
        if (StorageRate(plan, account.Subscription, EligibleUsage(account)) > 0)
        {
            if (!_cache.TryGetStorageLimit(ownerId, out limit))
            {
                outcome = default;
                return false;
            }
        }

        var stripe = StripeFor(ownerId);
        lock (stripe.Gate)
        {
            if (!fileCatalog.TryGetCachedProjectsBytes(ownerStorage.ProjectIds, out var objectBytes))
            {
                outcome = default;
                return false;
            }

            var usedBytes = objectBytes + ownerStorage.DatabaseBytes + ownerStorage.BackupBytes;
            outcome = ReserveForUploadLocked(stripe, ownerId, null, plan, limit, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, usedBytes);
            return true;
        }
    }

    private async ValueTask<UploadStorageReservationOutcome> ReserveUploadStorageSlowAsync(
        string ownerId,
        string projectId,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        CancellationToken cancellationToken)
    {
        var resolvedOutcome = await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken);
        if (resolvedOutcome is BillingStorageError resolveError)
        {
            return resolveError;
        }

        var resolved = resolvedOutcome switch
        {
            EffectiveProjectPlan value => value,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (resolved.IsPlatformExempt || resolved.Plan.Limits.MaxStorageBytes <= 0)
        {
            return UnlimitedUploadReservation(resolved.Plan.Slug, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes);
        }

        if (resolved.IsProjectOverride)
        {
            var projectKey = ProjectReservationKey(projectId);
            var projectStripe = StripeFor(projectKey);
            return await WithMeasuredProjectStorageAsync<UploadStorageReservationOutcome>(
                projectId,
                (storage, _) => storage switch
                {
                    StorageBreakdownBytes used => ReserveForUploadLocked(
                        projectStripe,
                        projectKey,
                        projectId,
                        resolved.Plan,
                        resolved.Plan.Limits.MaxStorageBytes,
                        declaredBytes,
                        maxObjectBytes,
                        chunkSliceBytes,
                        releasedBytes,
                        used.Total),
                    BillingStorageError s => s,
                },
                cancellationToken);
        }

        var account = resolved.OwnerBilling!;
        var info = account.Effective;
        var limit = await StorageLimitAsync(ownerId, info, account.Subscription, EligibleUsage(account), cancellationToken);
        var stripe = StripeFor(ownerId);
        return await WithMeasuredStorageAsync<UploadStorageReservationOutcome>(
            ownerId,
            (storage, _) => (storage, limit) switch
            {
                (StorageBreakdownBytes used, long cap) =>
                    ReserveForUploadLocked(stripe, ownerId, null, info, cap, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, used.Total),
                (StorageBreakdownBytes used, BillingStorageError unconfirmed) =>
                    ReserveForUploadLocked(stripe, ownerId, null, info, info.Limits.MaxStorageBytes, declaredBytes, maxObjectBytes, chunkSliceBytes, releasedBytes, used.Total) switch
                    {
                        UploadStorageReservation granted => granted,
                        PlanLimitExceeded => unconfirmed,
                        BillingStorageError failure => failure,
                    },
                (BillingStorageError s, _) => s,
            },
            cancellationToken);
    }

    private async ValueTask<T> WithMeasuredProjectStorageAsync<T>(
        string projectId,
        Func<StorageSumOutcome, long, T> applyLocked,
        CancellationToken cancellationToken)
    {
        var key = ProjectReservationKey(projectId);
        var stripe = StripeFor(key);
        await using var lease = await _storageGates.AcquireAsync(key, cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (stripe.Gate)
                {
                    stripe.PendingStorageReads.Add(key);
                }

                var storage = await MeasureSingleProjectStorageAsync(projectId, cancellationToken);
                lock (stripe.Gate)
                {
                    if (stripe.PendingStorageReads.Remove(key) || storage is BillingStorageError)
                    {
                        return applyLocked(storage, stripe.ReservedBytes.GetValueOrDefault(key));
                    }
                }
            }
        }
        finally
        {
            lock (stripe.Gate)
            {
                stripe.PendingStorageReads.Remove(key);
            }
        }
    }

    private async ValueTask<T> WithMeasuredStorageAsync<T>(
        string ownerId,
        Func<StorageSumOutcome, long, T> applyLocked,
        CancellationToken cancellationToken)
    {
        var stripe = StripeFor(ownerId);
        await using var lease = await _storageGates.AcquireAsync(ownerId, cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (stripe.Gate)
                {
                    stripe.PendingStorageReads.Add(ownerId);
                }

                var storage = await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken);
                lock (stripe.Gate)
                {
                    if (stripe.PendingStorageReads.Remove(ownerId) || storage is BillingStorageError)
                    {
                        return applyLocked(storage, stripe.ReservedBytes.GetValueOrDefault(ownerId));
                    }
                }
            }
        }
        finally
        {
            lock (stripe.Gate)
            {
                stripe.PendingStorageReads.Remove(ownerId);
            }
        }
    }

    private UploadStorageReservationOutcome ReserveForUploadLocked(
        ReservationStripe stripe,
        string reservationKey,
        string? projectId,
        PlanInfo plan,
        long limit,
        long? declaredBytes,
        long maxObjectBytes,
        long chunkSliceBytes,
        long releasedBytes,
        long usedBytes)
    {
        var reserved = stripe.ReservedBytes.GetValueOrDefault(reservationKey);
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
            stripe.ReservedBytes[reservationKey] = reserved + growth;
            if (projectId is not null)
            {
                if (!_cache.TryConsumeProjectStorageQuota(projectId, growth))
                {
                    _cache.InvalidateProjectStorageQuota(projectId);
                }
            }
            else if (!_cache.TryConsumeStorageQuota(reservationKey, growth))
            {
                _cache.InvalidateStorageQuota(reservationKey);
            }
        }

        var reservation = new StorageReservation(this, reservationKey, reserveBytes, replacementBytes, projectId);
        return new UploadStorageReservation(reservation, StorageResource, plan.Slug, limit, inUse);
    }

    internal void Release(string reservationKey, long bytes, string? projectId = null)
    {
        var stripe = StripeFor(reservationKey);
        lock (stripe.Gate)
        {
            stripe.PendingStorageReads.Remove(reservationKey);
            if (projectId is not null)
            {
                _cache.InvalidateProjectStorageQuotaIfExceeded(projectId);
            }
            else
            {
                _cache.InvalidateStorageQuotaIfExceeded(reservationKey);
            }

            var remaining = stripe.ReservedBytes.GetValueOrDefault(reservationKey) - bytes;
            if (remaining > 0)
            {
                stripe.ReservedBytes[reservationKey] = remaining;
            }
            else
            {
                stripe.ReservedBytes.Remove(reservationKey);
            }
        }
    }
}

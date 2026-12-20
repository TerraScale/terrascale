using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

internal sealed class OperationAllowance(string owner, string project, DateTimeOffset end,
    AnalyticsStore store, PeerDiscovery discovery, PeerHttpClient client, KeyedGatePool borrow)
{
    private readonly string _scope = FormattableString.Invariant($"{end:yyyy-MM}/{owner}/{project}");
    private Dictionary<string, long>? _transfers;
    private long _share;
    private long _net;
    private int _members;
    private int _emptyRevision;

    private readonly Lock _gate = new();
    private long _limit;
    private long _remote;
    private long _localPersisted;
    private long _local;
    private long _fastRemaining;
    private long _allocatedLocal;

    internal string OwnerId => owner;

    internal bool Exhausted
    {
        get
        {
            if (Volatile.Read(ref _fastRemaining) > 0)
            {
                return false;
            }

            lock (_gate)
            {
                var local = Math.Max(_localPersisted, _allocatedLocal - Volatile.Read(ref _fastRemaining));
                return _remote + local >= _limit;
            }
        }
    }

    internal bool HasRemaining
    {
        get
        {
            if (Volatile.Read(ref _fastRemaining) > 0)
            {
                return true;
            }

            lock (_gate)
            {
                ReclaimFastLocked();
                try
                {
                    return (_members == 1 || LoadTransfers()) && RemainingLocked > 0;
                }
                finally
                {
                    PublishFastLocked();
                }
            }
        }
    }

    private long RemainingLocked => Math.Min(_limit - _remote, _share + _net) - _local;

    private void ReclaimFastLocked()
    {
        var unused = Interlocked.Exchange(ref _fastRemaining, 0);
        _local = Math.Max(_localPersisted, _allocatedLocal - unused);
        _allocatedLocal = _local;
    }

    private void PublishFastLocked()
    {
        if (_members != 1 && _transfers is null)
        {
            _allocatedLocal = _local;
            Volatile.Write(ref _fastRemaining, 0);
            return;
        }

        var rem = RemainingLocked;
        if (rem > 0)
        {
            _allocatedLocal = _local + rem;
            Volatile.Write(ref _fastRemaining, rem);
        }
        else
        {
            _allocatedLocal = _local;
            Volatile.Write(ref _fastRemaining, 0);
        }
    }

    internal static OperationAllowance? Get(HttpContext context, ParsedDatabaseRouteFeature? route = null)
    {
        route ??= context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route is not null && route.EndpointGroup != EndpointGroups.Realtime)
        {
            return route.OperationAllowance;
        }

        return context.Features.Get<OperationAllowance>();
    }

    internal static void Set(HttpContext context, ParsedDatabaseRouteFeature? route, OperationAllowance? allowance)
    {
        route ??= context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route is not null && route.EndpointGroup != EndpointGroups.Realtime)
        {
            route.OperationAllowance = allowance;
            return;
        }

        context.Features.Set(allowance);
    }

    internal long? Grant(string recipient, OperationTransfer request)
    {
        lock (_gate)
        {
            ReclaimFastLocked();
            try
            {
                if (request.Scope != _scope || request.Limit != _limit || !LoadTransfers())
                {
                    return null;
                }

                var channel = "-" + recipient;
                var sent = _transfers!.GetValueOrDefault(channel);
                if (request.Received != sent || RemainingLocked <= 0)
                {
                    return sent;
                }

                var amount = Math.Min(RemainingLocked, Math.Max(request.Needed, Math.Min(65_536, RemainingLocked / 2)));
                if (!store.TryTransfers(_scope, _transfers!, channel, sent + amount))
                {
                    return null;
                }

                _net -= amount;
                return sent + amount;
            }
            finally
            {
                PublishFastLocked();
            }
        }
    }

    private bool LoadTransfers()
    {
        if (_transfers is not null) { return true; }
        var transfers = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!store.TryTransfers(_scope, transfers)) { return false; }
        _net = transfers.Sum(static pair => pair.Key[0] == '+' ? pair.Value : -pair.Value);
        _transfers = transfers;
        return true;
    }

    private bool Enough(int needed)
    {
        if (Volatile.Read(ref _members) == 1 || (needed > 0 && Volatile.Read(ref _fastRemaining) >= needed))
        {
            return true;
        }

        lock (_gate)
        {
            ReclaimFastLocked();
            try
            {
                return _members == 1 || (LoadTransfers() && RemainingLocked >= needed);
            }
            finally
            {
                PublishFastLocked();
            }
        }
    }

    internal ValueTask<bool> RefillAsync(string projectId, int needed, CancellationToken ct)
    {
        if (Volatile.Read(ref _members) == 1 || (needed > 0 && Volatile.Read(ref _fastRemaining) >= needed))
        {
            return ValueTask.FromResult(true);
        }

        return RefillSlowAsync(projectId, needed, ct);
    }

    private async ValueTask<bool> RefillSlowAsync(string projectId, int needed, CancellationToken ct)
    {
        var revision = Volatile.Read(ref _emptyRevision);
        if (Enough(needed)) { return true; }
        await using var lease = await borrow.AcquireAsync(_scope, ct);
        if (revision != Volatile.Read(ref _emptyRevision)) { return true; }
        var peers = discovery.GetPeers();
        var reachable = peers.Count + 1 == Volatile.Read(ref _members);
        foreach (var peer in peers)
        {
            var channel = "+" + peer.Node;
            OperationTransfer request;
            lock (_gate)
            {
                ReclaimFastLocked();
                try
                {
                    if (!LoadTransfers()) { return false; }
                    if (RemainingLocked >= needed || _limit - _remote <= _local) { return true; }
                    request = new(owner, projectId, _scope, _limit, _transfers!.GetValueOrDefault(channel), needed - RemainingLocked);
                }
                finally
                {
                    PublishFastLocked();
                }
            }
            var total = await client.RequestOperationsAsync(peer, request, ct);
            if (total is not { } received || received < request.Received)
            {
                reachable = false;
                continue;
            }
            if (received == request.Received) { continue; }
            lock (_gate)
            {
                ReclaimFastLocked();
                try
                {
                    if (!store.TryTransfers(_scope, _transfers!, channel, received)) { return false; }
                    _net += received - request.Received;
                    if (RemainingLocked >= needed) { return true; }
                }
                finally
                {
                    PublishFastLocked();
                }
            }
        }
        if (reachable && !Enough(1))
        {
            Interlocked.Increment(ref _emptyRevision);
        }
        return reachable || Enough(needed);
    }

    internal void Refresh(long limit, long persisted, long localPersisted, int size, int rank)
    {
        lock (_gate)
        {
            ReclaimFastLocked();
            Volatile.Write(ref _members, size);
            _share = limit / size + (rank < limit % size ? 1 : 0);
            _limit = limit;
            _localPersisted = Math.Clamp(localPersisted, 0, Math.Max(persisted, 0));
            _remote = Math.Max(persisted, 0) - _localPersisted;
            _local = Math.Max(_local, _localPersisted);
            PublishFastLocked();
        }
    }

    internal static async ValueTask<QuotaCheckOutcome> ReserveSingleAsync(HttpContext context, string projectId, QuotaCheckOutcome quota)
    {
        var route = context.Features.Get<ParsedDatabaseRouteFeature>();
        if (quota is not QuotaAvailable { Operations: { } allowance } available
            || Get(context, route) is not null)
        {
            return quota;
        }

        if (!allowance.TryReserve(1))
        {
            if (!await allowance.RefillAsync(projectId, 1, context.RequestAborted))
            {
                return new BillingStorageError("The remaining operation allowance could not be confirmed with the other regions.");
            }
            if (!allowance.TryReserve(1))
            {
                return new PlanLimitExceeded(available.Resource, available.PlanSlug, available.Limit, available.Limit);
            }
        }

        Set(context, route, allowance);
        return quota;
    }

    internal bool TryReserve(int count)
    {
        if (count < 0)
        {
            return false;
        }

        if (count > 0)
        {
            var rem = Volatile.Read(ref _fastRemaining);
            while (rem >= count)
            {
                var prev = Interlocked.CompareExchange(ref _fastRemaining, rem - count, rem);
                if (prev == rem)
                {
                    return true;
                }

                rem = prev;
            }
        }

        lock (_gate)
        {
            ReclaimFastLocked();
            if (_members != 1 && !LoadTransfers())
            {
                return false;
            }

            var ok = count <= RemainingLocked;
            if (ok)
            {
                _local += count;
            }

            PublishFastLocked();
            return ok;
        }
    }

    internal void Release(int count)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_gate)
        {
            ReclaimFastLocked();
            _local = Math.Max(_localPersisted, _local - count);
            PublishFastLocked();
        }
    }
}

internal sealed class BatchReservation(HttpContext context) : IDisposable
{
    private readonly OperationAllowance? _allowance = OperationAllowance.Get(context) ?? context.Features.Get<OperationAllowance>();
    private int _reserved;

    internal sealed class UnconfirmedAllowance { }

    internal static readonly UnconfirmedAllowance Unconfirmed = new();

    private sealed class BatchDenial : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            var result = httpContext.Features.Get<UnconfirmedAllowance>() is not null
                ? RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "quota_unavailable",
                    "We could not confirm the remaining allowance. Try again shortly.")
                : RequestAuth.ErrorResult(
                    StatusCodes.Status402PaymentRequired,
                    "plan_limit_exceeded",
                    "This batch exceeds your remaining database operations. Submit fewer items or review your allowance in Billing.");
            return result.ExecuteAsync(httpContext);
        }
    }

    private static readonly BatchDenial Denial = new();

    internal static IResult Exceeded() => Denial;

    internal bool TryReserve(int count)
    {
        if (_allowance is not null && !_allowance.TryReserve(count))
        {
            return false;
        }

        _reserved += count;
        return true;
    }

    internal void Commit(int count)
    {
        _reserved -= count;
        ParsedDatabaseRouteFeature.RecordDocumentWork(context, rowsWritten: count);
    }

    public void Dispose()
    {
        if (_reserved > 0)
        {
            _allowance?.Release(_reserved);
            _reserved = 0;
        }
    }
}

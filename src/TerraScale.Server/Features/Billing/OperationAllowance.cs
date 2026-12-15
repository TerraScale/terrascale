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

    internal bool Exhausted => Volatile.Read(ref _remote) + Volatile.Read(ref _local) >= Volatile.Read(ref _limit);

    private long Remaining => Math.Min(_limit - _remote, _share + _net) - _local;

    internal long? Grant(string recipient, OperationTransfer request)
    {
        lock (_gate)
        {
            if (request.Scope != _scope || request.Limit != _limit || !LoadTransfers())
            {
                return null;
            }

            var channel = "-" + recipient;
            var sent = _transfers!.GetValueOrDefault(channel);
            if (request.Received != sent || Remaining <= 0)
            {
                return sent;
            }

            var amount = Math.Min(_share + _net - _local, Math.Max(request.Needed, Math.Min(65_536, Remaining / 2)));
            if (!store.TryTransfers(_scope, _transfers!, channel, sent + amount))
            {
                return null;
            }

            _net -= amount;
            return sent + amount;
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
        lock (_gate)
        {
            return _members == 1 || (LoadTransfers() && Remaining >= needed);
        }
    }

    internal async ValueTask<bool> RefillAsync(string projectId, int needed, CancellationToken ct)
    {
        var revision = Volatile.Read(ref _emptyRevision);
        if (Enough(needed)) { return true; }
        await using var lease = await borrow.AcquireAsync(_scope, ct);
        if (revision != Volatile.Read(ref _emptyRevision)) { return true; }
        var peers = discovery.GetPeers();
        var reachable = peers.Count + 1 == _members;
        foreach (var peer in peers)
        {
            var channel = "+" + peer.Node;
            OperationTransfer request;
            lock (_gate)
            {
                if (!LoadTransfers()) { return false; }
                if (Remaining >= needed || _limit - _remote <= _local) { return true; }
                request = new(owner, projectId, _scope, _limit, _transfers!.GetValueOrDefault(channel), needed - Remaining);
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
                if (!store.TryTransfers(_scope, _transfers!, channel, received)) { return false; }
                _net += received - request.Received;
                if (Remaining >= needed) { return true; }
            }
        }
        if (reachable && !Enough(1))
        {
            Interlocked.Increment(ref _emptyRevision);
        }
        return reachable || Enough(1);
    }

    internal void Refresh(long limit, long persisted, long localPersisted, int size, int rank)
    {
        lock (_gate)
        {
            _members = size;
            _share = limit / size + (rank < limit % size ? 1 : 0);
            _limit = limit;
            _localPersisted = Math.Clamp(localPersisted, 0, Math.Max(persisted, 0));
            _remote = Math.Max(persisted, 0) - _localPersisted;
            _local = Math.Max(_local, _localPersisted);
        }
    }

    internal static async ValueTask<QuotaCheckOutcome> ReserveSingleAsync(HttpContext context, string projectId, QuotaCheckOutcome quota)
    {
        if (quota is not QuotaAvailable { Operations: { } allowance } available
            || context.Features.Get<OperationAllowance>() is not null)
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

        context.Features.Set(allowance);
        return quota;
    }

    internal bool TryReserve(int count)
    {
        lock (_gate)
        {
            if (count < 0 || (_members != 1 && !LoadTransfers()) || count > Remaining)
            {
                return false;
            }

            _local += count;
            return true;
        }
    }

    internal void Release(int count)
    {
        lock (_gate)
        {
            _local = Math.Max(_localPersisted, _local - count);
        }
    }
}

internal sealed class BatchReservation(HttpContext context) : IDisposable
{
    private readonly OperationAllowance? _allowance = context.Features.Get<OperationAllowance>();
    private int _reserved;

    internal static IResult Exceeded() => RequestAuth.ErrorResult(
        StatusCodes.Status402PaymentRequired,
        "plan_limit_exceeded",
        "This batch exceeds your remaining database operations. Submit fewer items or review your allowance in Billing.");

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

using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

internal sealed class OperationAllowance
{
    private readonly Lock _gate = new();
    private long _limit;
    private long _used;
    private long _persisted;

    internal bool Exhausted => Volatile.Read(ref _used) >= Volatile.Read(ref _limit);

    internal void Refresh(long limit, long persisted)
    {
        lock (_gate)
        {
            _limit = limit;
            _persisted = persisted;
            _used = Math.Max(_used, persisted);
        }
    }

    internal static QuotaCheckOutcome ReserveSingle(HttpContext context, QuotaCheckOutcome quota)
    {
        if (quota is not QuotaAvailable { Operations: { } allowance } available
            || context.Features.Get<OperationAllowance>() is not null)
        {
            return quota;
        }

        if (!allowance.TryReserve(1))
        {
            return new PlanLimitExceeded(available.Resource, available.PlanSlug, available.Limit, available.Limit);
        }

        context.Features.Set(allowance);
        return quota;
    }

    internal bool TryReserve(int count)
    {
        lock (_gate)
        {
            if (count < 0 || count > _limit - _used)
            {
                return false;
            }

            _used += count;
            return true;
        }
    }

    internal void Release(int count)
    {
        lock (_gate)
        {
            _used = Math.Max(_persisted, _used - count);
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
        context.Features.Set(new DocumentWork(RowsWritten: count));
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

using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

internal sealed class OperationAllowance(long remaining)
{
    private long _remaining = remaining;

    internal bool Exhausted => Interlocked.Read(ref _remaining) <= 0;

    internal bool TryReserve(int count)
    {
        var available = Interlocked.Read(ref _remaining);
        while (available >= count)
        {
            var observed = Interlocked.CompareExchange(ref _remaining, available - count, available);
            if (observed == available)
            {
                return true;
            }

            available = observed;
        }

        return false;
    }

    internal void RecordSingle() => Interlocked.Decrement(ref _remaining);

    internal void Release(int count) => Interlocked.Add(ref _remaining, count);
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

        _reserved = count;
        return true;
    }

    internal void Commit(int count)
    {
        _reserved = 0;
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

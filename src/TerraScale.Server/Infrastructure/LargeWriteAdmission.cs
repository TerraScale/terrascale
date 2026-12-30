using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Infrastructure;

public sealed record LargeWriteBusy(string Reason);

public readonly union LargeWriteTurnOutcome(LargeWriteTurn, LargeWriteBusy);

public static class LargeWrites
{
    public const long MaxBodyBytes = 32L * 1024 * 1024;
    public const string BusyCode = "large_write_busy";
    public const int BusyRetryAfterSeconds = 2;
    public const int LargeOperationCount = 1000;

    private static readonly object LargeBody = new();

    public static bool IsLargeWriteRoute(string method, string path)
    {
        if (!HttpMethods.IsPost(method))
        {
            return false;
        }

        var s = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var offset = s.Length > 0 && Is(s[0], "projects") ? 2 : 0;
        if (s.Length < offset + 3 || !Is(s[offset], "databases") || (offset == 2 && !Is(s[0], "projects")))
        {
            return false;
        }

        var rest = s.Length - offset - 2;
        return (rest == 1 && Is(s[offset + 2], "transactions"))
            || (rest == 4 && Is(s[offset + 2], "collections") && Is(s[offset + 4], "bulk") && Is(s[offset + 5], "insert"));
    }

    internal static void MarkLargeBody(HttpContext context) => context.Items[LargeBody] = true;

    internal static bool HasLargeBody(HttpContext context) => context.Items.ContainsKey(LargeBody);

    public static bool IsLimited(HttpContext context, int operations)
    {
        ArgumentNullException.ThrowIfNull(context);
        return operations > DocumentEngine.InternalBatchOperations || HasLargeBody(context);
    }

    public static IResult Busy(LargeWriteBusy busy) => new BusyResult(busy.Reason);

    public static async ValueTask<IResult> InTurnAsync(LargeWriteTurnOutcome outcome, Func<ValueTask<IResult>> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return outcome switch
        {
            LargeWriteBusy busy => Busy(busy),
            LargeWriteTurn turn => await HeldAsync(turn, run).ConfigureAwait(false),
        };
    }

    private static async ValueTask<IResult> HeldAsync(LargeWriteTurn turn, Func<ValueTask<IResult>> run)
    {
        using (turn)
        {
            return await run().ConfigureAwait(false);
        }
    }

    private static bool Is(string segment, string expected) => string.Equals(segment, expected, StringComparison.OrdinalIgnoreCase);

    private sealed class BusyResult(string reason) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            httpContext.Response.Headers.RetryAfter = BusyRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            httpContext.Response.Headers.CacheControl = "no-store";
            RequestErrorContext.SetCode(httpContext, BusyCode);
            return httpContext.Response.WriteAsJsonAsync(
                new ApiError(BusyCode, $"{reason} Nothing was written; repeat the same request after the Retry-After delay.", httpContext.TraceIdentifier),
                ServerJson.Options,
                contentType: null,
                httpContext.RequestAborted);
        }
    }
}

public sealed class LargeWriteAdmission(TimeProvider timeProvider)
{
    public const int MemoryFactor = 10;
    public const int ChunkBytes = 1024 * 1024;
    public const int MinBodyBytesPerSecond = 64 * 1024;
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);

    private const long MaxBudgetBytes = 1024L * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly LinkedList<object> _bodies = [];
    private long _inUse;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long BudgetBytes { get; } = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4, ChunkBytes * (long)MemoryFactor, MaxBudgetBytes);

    internal async ValueTask<bool> TryReserveAsync(object body, long bytes, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetTimestamp() + (long)(MaxWait.TotalSeconds * timeProvider.TimestampFrequency);
        while (true)
        {
            Task released;
            lock (_gate)
            {
                if (_bodies.Find(body) is not { } place)
                {
                    place = _bodies.AddLast(body);
                }

                if (place.Previous is null || _inUse + bytes <= BudgetBytes)
                {
                    _inUse += bytes;
                    return true;
                }

                released = _released.Task;
            }

            var now = timeProvider.GetTimestamp();
            if (now >= deadline)
            {
                return false;
            }

            try
            {
                await released.WaitAsync(timeProvider.GetElapsedTime(now, deadline), timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    public void Release(object body, long bytes)
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            _ = _bodies.Remove(body);
            _inUse = Math.Max(0, _inUse - bytes);
            released = _released;
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        released.TrySetResult();
    }
}

public sealed class LargeWriteTurn : IDisposable
{
    internal static readonly LargeWriteTurn Free = new(null);

    private LargeWriteTurns? _owner;

    internal LargeWriteTurn(LargeWriteTurns? owner) => _owner = owner;

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
}

public sealed class LargeWriteTurns(TimeProvider timeProvider)
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly int _capacity = Math.Max(1, Environment.ProcessorCount);
    private readonly Dictionary<string, Queue<TaskCompletionSource<bool>>> _waiting = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private int _running;

    public async ValueTask<LargeWriteTurnOutcome> EnterAsync(string projectId, int operations, CancellationToken cancellationToken)
    {
        if (operations <= LargeWrites.LargeOperationCount)
        {
            return LargeWriteTurn.Free;
        }

        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_running < _capacity && _order.Count == 0)
            {
                _running++;
                return new LargeWriteTurn(this);
            }

            if (!_waiting.TryGetValue(projectId, out var queue))
            {
                queue = new Queue<TaskCompletionSource<bool>>();
                _waiting[projectId] = queue;
                _order.Enqueue(projectId);
            }

            queue.Enqueue(waiter);
        }

        try
        {
            await waiter.Task.WaitAsync(MaxWait, timeProvider, cancellationToken).ConfigureAwait(false);
            return new LargeWriteTurn(this);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            if (!waiter.TrySetResult(false) && waiter.Task.Result)
            {
                Release();
            }

            return ex is TimeoutException
                ? new LargeWriteBusy($"Large writes wait for a free turn on this server, and none came within {MaxWait.TotalSeconds:0} s.")
                : new LargeWriteBusy("The request was cancelled while it waited for a turn.");
        }
    }

    internal void Release()
    {
        lock (_gate)
        {
            while (_order.TryDequeue(out var projectId))
            {
                var queue = _waiting[projectId];
                var granted = false;
                while (queue.TryDequeue(out var next))
                {
                    if (next.TrySetResult(true))
                    {
                        granted = true;
                        break;
                    }
                }

                if (queue.Count > 0)
                {
                    _order.Enqueue(projectId);
                }
                else
                {
                    _waiting.Remove(projectId);
                }

                if (granted)
                {
                    return;
                }
            }

            _running--;
        }
    }
}

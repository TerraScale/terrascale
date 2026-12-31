using System.Text;

namespace TerraScale.Hosting;

public delegate void AppFaultLog(AppInvocation invocation, string exportName, GuestFault fault, string message);

public readonly record struct AppExecutionMetrics(
    AppInvocation Invocation,
    string ExportName,
    TimeSpan Duration,
    TimeSpan Processor,
    int RequestBytes,
    int ResponseBytes,
    bool Succeeded,
    GuestFault? Fault,
    string? ErrorCode);

public delegate void AppCallMetric(AppExecutionMetrics metrics);

public sealed partial class AppExecutor : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxQueued = 2048;
    public const int DefaultMaxQueuedPerApp = 512;
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(5);

    private readonly AppModuleCache _cache;
    private readonly AppWasmThreads _threads;
    private readonly TimeProvider _time;
    private readonly AppFaultLog? _faultLog;
    private readonly AppCallMetric? _callMetric;
    private readonly AppMemoryBudget _memoryBudget;
    private readonly TimeSpan _maxWait;
    private readonly AppInvocationGate _globalGate;
    private readonly PerAppConcurrencyGate _perAppGate;
    private int _disposed;

    public AppExecutor(
        AppModuleCache cache,
        AppWasmThreads threads,
        TimeProvider time,
        AppFaultLog? faultLog = null,
        int maxQueued = DefaultMaxQueued,
        int maxQueuedPerApp = DefaultMaxQueuedPerApp,
        TimeSpan? maxWait = null,
        AppCallMetric? callMetric = null,
        int maxActivePerApp = 0,
        AppMemoryBudget? memoryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueued);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueuedPerApp);

        _cache = cache;
        _threads = threads;
        _time = time;
        _faultLog = faultLog;
        _callMetric = callMetric;
        _memoryBudget = memoryBudget ?? AppMemoryBudget.Default;
        _maxWait = maxWait ?? DefaultMaxWait;
        if (_maxWait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWait));
        }

        _globalGate = new AppInvocationGate(threads.ThreadCount, maxQueued, maxQueuedPerApp, _maxWait, time, maxActivePerApp);
        _perAppGate = new PerAppConcurrencyGate(maxQueued, maxQueuedPerApp, time);
    }

    public int MaxActiveThreadsPerApp => _globalGate.MaxActivePerApp;

    public int ActiveThreads => _globalGate.ActiveCount;

    public int QueuedCount => _globalGate.QueuedCount + _perAppGate.QueuedCount;

    public ValueTask<AppCallResult> InvokeAsync(
        AppInvocation invocation,
        AppModuleSource source,
        AppCall call,
        CancellationToken cancellationToken = default) =>
        InvokeCoreAsync(invocation, source, call, null, cancellationToken);

    public ValueTask<AppCallResult> InvokeAsync(
        AppInvocation invocation,
        AppModuleSource source,
        AppCall call,
        Action<TimeSpan>? onProcessor,
        CancellationToken cancellationToken = default) =>
        InvokeCoreAsync(invocation, source, call, onProcessor, cancellationToken);

    private async ValueTask<AppCallResult> InvokeCoreAsync(
        AppInvocation invocation,
        AppModuleSource source,
        AppCall call,
        Action<TimeSpan>? onProcessor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(call);

        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0)
        {
            return HostingError.Busy();
        }

        if (string.IsNullOrWhiteSpace(call.Export))
        {
            return HostingError.Invalid("The application export name is invalid.");
        }

        if (call.Body.Length > AppPlatformLimits.MaxRequestBytes)
        {
            return HostingError.Invalid("The application request body is too large.");
        }

        var now = _time.GetUtcNow();
        var remaining = invocation.Deadline - now;
        if (remaining <= TimeSpan.Zero)
        {
            return TimeoutError();
        }

        var trace = invocation.Trace;
        var queueStart = AppTraceTiming.Start(trace);
        var waitDeadline = now + (remaining < _maxWait ? remaining : _maxWait);
        var concurrencyLimit = Math.Max(1, source.Manifest.Limits.Concurrency);
        var perAppWait = waitDeadline - now;
        if (!await _perAppGate.EnterAsync(source.Key, concurrencyLimit, perAppWait, cancellationToken).ConfigureAwait(false))
        {
            var err = invocation.Deadline <= _time.GetUtcNow() ? TimeoutError() : HostingError.Busy();
            AppTraceTiming.Record(trace, "runtime", "queue_wait", queueStart, err.Code);
            return err;
        }

        var ownsPerApp = true;
        var ownsGlobal = false;
        AppCachedModule? cached = null;
        AppMemoryBudget.MemoryLease? memoryLease = null;

        try
        {
            var acquired = await _cache.AcquireAsync(source, cancellationToken).ConfigureAwait(false);
            var initial = acquired switch
            {
                AppCachedModule ready => (Ready: (AppCachedModule?)ready, Error: (HostingError?)null),
                HostingError error => (null, error),
            };
            if (initial.Ready is null)
            {
                return initial.Error!;
            }

            cached = initial.Ready;

            var globalWait = RemainingWait(waitDeadline, invocation.Deadline);
            if (!await _globalGate.EnterAsync(source.Key, globalWait, cancellationToken).ConfigureAwait(false))
            {
                var err = invocation.Deadline <= _time.GetUtcNow() ? TimeoutError() : HostingError.Busy();
                AppTraceTiming.Record(trace, "runtime", "queue_wait", queueStart, err.Code);
                return err;
            }

            ownsGlobal = true;

            if (invocation.Deadline <= _time.GetUtcNow())
            {
                return TimeoutError();
            }

            var memWait = RemainingWait(waitDeadline, invocation.Deadline);
            var memCharge = AppMemoryBudget.EstimateExecutionBytes(source.Manifest.Limits.MemoryMb);
            memoryLease = await _memoryBudget.AcquireExecutionAsync(memCharge, memWait, cancellationToken).ConfigureAwait(false);
            if (memoryLease is null)
            {
                var err = invocation.Deadline <= _time.GetUtcNow() ? TimeoutError() : HostingError.Busy();
                AppTraceTiming.Record(trace, "runtime", "queue_wait", queueStart, err.Code);
                return err;
            }

            AppTraceTiming.Record(trace, "runtime", "queue_wait", queueStart, "ok");
            byte[] requestFrame;
            try
            {
                requestFrame = AbiFrame.Write(invocation.Manifest.Wire, call.Meta, call.Body);
            }
            catch (ArgumentException)
            {
                return HostingError.Invalid("The application request is invalid.");
            }

            var capturedModule = cached;
            var capturedKey = source.Key;
            var capturedLease = memoryLease;

            var enqueued = _threads.TryEnqueue(
                capturedModule,
                call.Export,
                requestFrame,
                invocation,
                () =>
                {
                    capturedModule.Release();
                    capturedLease.Dispose();
                    _globalGate.Exit(capturedKey);
                    _perAppGate.Exit(capturedKey);
                },
                cancellationToken,
                out var workTask);

            if (!enqueued)
            {
                return HostingError.Busy();
            }

            cached = null;
            memoryLease = null;
            ownsGlobal = false;
            ownsPerApp = false;

            var exec = await workTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return CompleteExecution(invocation, call.Export, requestFrame.Length, exec, onProcessor, cancellationToken);
        }
        finally
        {
            cached?.Release();
            memoryLease?.Dispose();
            if (ownsGlobal)
            {
                _globalGate.Exit(source.Key);
            }

            if (ownsPerApp)
            {
                _perAppGate.Exit(source.Key);
            }
        }
    }

    private TimeSpan RemainingWait(DateTimeOffset waitDeadline, DateTimeOffset invocationDeadline)
    {
        var now = _time.GetUtcNow();
        var cap = waitDeadline < invocationDeadline ? waitDeadline : invocationDeadline;
        var delta = cap - now;
        return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
    }

    internal AppCallResult CompleteExecution(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        Action<TimeSpan>? onProcessor,
        CancellationToken cancellationToken)
    {
        if (onProcessor is not null)
        {
            try
            {
                onProcessor(exec.Processor);
            }
            catch (Exception)
            {
            }
        }

        return exec.Outcome switch
        {
            AppCallOutput output => CompleteOutput(invocation, exportName, requestBytes, exec, output),
            GuestFailure failure => CompleteGuestFailure(invocation, exportName, requestBytes, exec, failure),
            AppWasmCancelled => CompleteCancelled(invocation, exportName, requestBytes, exec, cancellationToken),
            HostingError error => CompleteHostingError(invocation, exportName, requestBytes, exec, error),
        };
    }

    private AppCallResult CompleteOutput(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        AppCallOutput output)
    {
        ReportMetrics(new AppExecutionMetrics(
            invocation,
            exportName,
            exec.Duration,
            exec.Processor,
            requestBytes,
            output.Body.Length,
            true,
            null,
            null));
        return output;
    }

    private AppCallResult CompleteGuestFailure(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        GuestFailure failure)
    {
        if (invocation.Trigger == AppTrigger.Describe && failure.Fault == GuestFault.MissingExport)
        {
            return MapGuestFailure(failure.Fault);
        }

        var mapped = LogAndMapFailure(invocation, exportName, failure);
        ReportMetrics(new AppExecutionMetrics(
            invocation,
            exportName,
            exec.Duration,
            exec.Processor,
            requestBytes,
            0,
            false,
            failure.Fault,
            mapped.Code));
        return mapped;
    }

    private AppCallResult CompleteCancelled(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        CancellationToken cancellationToken)
    {
        ReportMetrics(new AppExecutionMetrics(
            invocation,
            exportName,
            exec.Duration,
            exec.Processor,
            requestBytes,
            0,
            false,
            GuestFault.Cancelled,
            "app_cancelled"));
        throw new OperationCanceledException(cancellationToken);
    }

    private AppCallResult CompleteHostingError(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        HostingError error)
    {
        ReportMetrics(new AppExecutionMetrics(
            invocation,
            exportName,
            exec.Duration,
            exec.Processor,
            requestBytes,
            0,
            false,
            null,
            error.Code));
        return error;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var globalDrain = _globalGate.CloseAsync();
        var perAppDrain = _perAppGate.CloseAsync();
        await Task.WhenAll(globalDrain, perAppDrain).ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void ReportMetrics(AppExecutionMetrics metrics)
    {
        if (_callMetric is null)
        {
            return;
        }

        try
        {
            _callMetric(metrics);
        }
        catch (Exception)
        {
        }
    }

    private HostingError LogAndMapFailure(AppInvocation invocation, string exportName, GuestFailure failure)
    {
        LogFault(invocation, exportName, failure);
        return failure.UncaughtException
            ? new HostingError(502, "app_failed", "The application threw an uncaught exception.")
            : MapGuestFailure(failure.Fault);
    }

    private void LogFault(AppInvocation invocation, string exportName, GuestFailure failure)
    {
        if (_faultLog is null)
        {
            return;
        }

        var truncated = TruncateUtf8(failure.Message, AppPlatformLimits.MaxErrorText);
        try
        {
            _faultLog(invocation, exportName, failure.Fault, truncated);
        }
        catch (Exception)
        {
        }
    }

    private static HostingError MapGuestFailure(GuestFault fault) => fault switch
    {
        GuestFault.Trap => HostingError.Failed(),
        GuestFault.Fuel => new HostingError(504, "app_timeout", "The application exceeded its execution limit."),
        GuestFault.Memory => new HostingError(502, "app_memory_limit", "The application exceeded its memory limit."),
        GuestFault.Cancelled => TimeoutError(),
        GuestFault.MissingExport => new HostingError(502, "app_missing_export", "The application does not provide the requested handler."),
        GuestFault.Reported => HostingError.Failed(),
        GuestFault.Malformed => HostingError.Failed(),
        _ => HostingError.Failed(),
    };

    private static HostingError TimeoutError() =>
        new(504, "app_timeout", "The application did not finish before the deadline.");

    private static string TruncateUtf8(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
            {
                break;
            }

            bytes += runeBytes;
            length += rune.Utf16SequenceLength;
        }

        return text[..length];
    }

    private sealed class PerAppConcurrencyGate(int maxQueued, int maxQueuedPerApp, TimeProvider time)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<AppKey, Lane> _lanes = [];
        private int _totalActive;
        private int _totalQueued;
        private bool _closed;
        private TaskCompletionSource? _drained;

        public int QueuedCount
        {
            get
            {
                lock (_gate)
                {
                    return _totalQueued;
                }
            }
        }

        public async ValueTask<bool> EnterAsync(AppKey key, int limit, TimeSpan maxWait, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waiter waiter;
            lock (_gate)
            {
                if (_closed)
                {
                    return false;
                }

                if (!_lanes.TryGetValue(key, out var lane))
                {
                    lane = new Lane(key);
                    _lanes.Add(key, lane);
                }

                if (lane.Active < limit && lane.Waiters.Count == 0)
                {
                    lane.Active++;
                    _totalActive++;
                    return true;
                }

                if (maxWait <= TimeSpan.Zero || _totalQueued >= maxQueued || lane.Waiters.Count >= maxQueuedPerApp)
                {
                    return false;
                }

                waiter = new Waiter(this, lane, limit);
                waiter.Node = lane.Waiters.AddLast(waiter);
                _totalQueued++;
            }

            using var timer = time.CreateTimer(static state => ((Waiter)state!).Expire(), waiter, maxWait, Timeout.InfiniteTimeSpan);
            using var registration = ct.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            return await waiter.Task.ConfigureAwait(false);
        }

        public void Exit(AppKey key)
        {
            List<Waiter>? granted = null;
            lock (_gate)
            {
                if (!_lanes.TryGetValue(key, out var lane))
                {
                    return;
                }

                lane.Active--;
                _totalActive--;

                while (lane.Waiters.First is { } node && lane.Active < node.Value.Limit)
                {
                    var waiter = node.Value;
                    lane.Waiters.RemoveFirst();
                    waiter.Node = null;
                    _totalQueued--;
                    lane.Active++;
                    _totalActive++;
                    granted ??= [];
                    granted.Add(waiter);
                }

                if (lane.Active == 0 && lane.Waiters.Count == 0)
                {
                    _lanes.Remove(key);
                }

                if (_closed && _totalActive == 0)
                {
                    _drained?.TrySetResult();
                }
            }

            if (granted is not null)
            {
                foreach (var waiter in granted)
                {
                    waiter.Grant();
                }
            }
        }

        public Task CloseAsync()
        {
            List<Waiter> rejected = [];
            Task drained;
            lock (_gate)
            {
                _closed = true;
                foreach (var lane in _lanes.Values)
                {
                    while (lane.Waiters.First is { } node)
                    {
                        var waiter = node.Value;
                        lane.Waiters.RemoveFirst();
                        waiter.Node = null;
                        _totalQueued--;
                        rejected.Add(waiter);
                    }
                }

                List<AppKey>? empty = null;
                foreach (var (key, lane) in _lanes)
                {
                    if (lane.Active == 0)
                    {
                        empty ??= [];
                        empty.Add(key);
                    }
                }

                if (empty is not null)
                {
                    foreach (var key in empty)
                    {
                        _lanes.Remove(key);
                    }
                }

                _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = _totalActive == 0 ? Task.CompletedTask : _drained.Task;
            }

            foreach (var waiter in rejected)
            {
                waiter.Reject();
            }

            return drained;
        }

        private bool TryRemove(Waiter waiter)
        {
            lock (_gate)
            {
                if (waiter.Node is null)
                {
                    return false;
                }

                var lane = waiter.Lane;
                lane.Waiters.Remove(waiter.Node);
                waiter.Node = null;
                _totalQueued--;
                if (lane.Active == 0 && lane.Waiters.Count == 0)
                {
                    _lanes.Remove(lane.Key);
                }

                return true;
            }
        }

        private sealed class Lane(AppKey key)
        {
            public AppKey Key { get; } = key;
            public int Active { get; set; }
            public LinkedList<Waiter> Waiters { get; } = new();
        }

        private sealed class Waiter(PerAppConcurrencyGate owner, Lane lane, int limit)
        {
            private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Lane Lane { get; } = lane;
            public int Limit { get; } = limit;
            public LinkedListNode<Waiter>? Node { get; set; }
            public Task<bool> Task => _completion.Task;

            public void Grant() => _completion.TrySetResult(true);

            public void Reject() => _completion.TrySetResult(false);

            public void Expire()
            {
                if (owner.TryRemove(this))
                {
                    Reject();
                }
            }

            public void Cancel(CancellationToken token)
            {
                if (owner.TryRemove(this))
                {
                    _completion.TrySetCanceled(token);
                }
            }
        }
    }
}

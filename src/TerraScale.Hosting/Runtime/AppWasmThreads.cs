using System.Diagnostics;

namespace TerraScale.Hosting;

internal readonly record struct AppWasmCancelled;

internal readonly union AppWasmOutcome(AppCallOutput, GuestFailure, AppWasmCancelled, HostingError);

internal readonly record struct AppWasmExecutionResult(
    AppWasmOutcome Outcome,
    TimeSpan Duration,
    TimeSpan Processor);

public sealed class AppWasmThreads : IAsyncDisposable, IDisposable
{
    public const string WasmThreadsEnv = "TS_APPS_WASM_THREADS";
    public const int MinThreads = 2;
    public const int MaxThreads = 128;
    private const int DefaultMinThreads = 2;
    private const int DefaultMaxThreads = 32;
    private const int WorkerNiceness = 10;
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(30);

    private readonly TimeProvider _time;
    private readonly Thread[] _threads;
    private readonly Lock _gate = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _aliveThreads;
    private bool _closing;

    public AppWasmThreads(TimeProvider time, int threadCount = 0)
    {
        ArgumentNullException.ThrowIfNull(time);

        _time = time;
        var count = threadCount > 0
            ? Math.Clamp(threadCount, 1, MaxThreads)
            : ComputeDefaultThreadCount();
        _aliveThreads = count;
        _threads = new Thread[count];

        for (var i = 0; i < count; i++)
        {
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"terrascale-wasm-{i}",
            };
            _threads[i] = thread;
            thread.Start();
        }
    }

    public static int ComputeDefaultThreadCount()
    {
        var limits = RuntimeLimits.Current;
        var pidsCap = limits.PidsLimit is { } pids && pids > 0
            ? Math.Max(DefaultMinThreads, Math.Min(MaxThreads, pids / 64))
            : MaxThreads;

        var configured = RuntimeLimits.ReadOptionalEnvInt(WasmThreadsEnv, 1, Math.Min(MaxThreads, pidsCap));
        if (configured is { } explicitCount)
        {
            return explicitCount;
        }

        return Math.Clamp(limits.EffectiveCores * 2, DefaultMinThreads, Math.Min(DefaultMaxThreads, pidsCap));
    }

    public int ThreadCount => _threads.Length;

    internal bool TryEnqueue(
        AppCachedModule cached,
        string exportName,
        byte[] requestFrame,
        AppInvocation invocation,
        Action onCleanup,
        CancellationToken callerToken,
        out Task<AppWasmExecutionResult> task)
    {
        var item = new WorkItem(
            _time,
            cached,
            exportName,
            requestFrame,
            invocation,
            onCleanup,
            callerToken);

        lock (_gate)
        {
            if (_closing)
            {
                task = Task.FromResult(new AppWasmExecutionResult(HostingError.Busy(), TimeSpan.Zero, TimeSpan.Zero));
                return false;
            }

            _queue.Enqueue(item);
        }

        _signal.Release();
        task = item.Task;
        return true;
    }

    internal static AppWasmExecutionResult ExecuteInline(
        TimeProvider time,
        AppCachedModule cached,
        string exportName,
        byte[] requestFrame,
        AppInvocation invocation,
        CancellationToken callerToken)
    {
        var wallStart = Stopwatch.GetTimestamp();
        var trace = invocation.Trace;
        AppWasmOutcome outcome = HostingError.Failed();
        AppManagedInstanceLease? lease = null;
        var healthy = false;
        var countCall = false;
        var processor = TimeSpan.Zero;

        try
        {
            if (callerToken.IsCancellationRequested)
            {
                outcome = new AppWasmCancelled();
                return new AppWasmExecutionResult(outcome, Stopwatch.GetElapsedTime(wallStart), processor);
            }

            var remaining = invocation.Deadline - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                outcome = new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired before execution.");
                return new AppWasmExecutionResult(outcome, Stopwatch.GetElapsedTime(wallStart), processor);
            }

            var startStamp = AppTraceTiming.Start(trace);
            var acquisition = cached.Manager.AcquireAsync(
                cached.Source, cached.Module, invocation,
                room: AppInstanceFrames.ResolveRoom(invocation, requestFrame),
                estimatedInstanceBytes: cached.IdleChargeBytes,
                tryAcquireModuleOwner: cached.TryAcquireForRefill,
                releaseModuleOwner: cached.Release,
                cancellationToken: callerToken);
            var acquired = acquisition.IsCompletedSuccessfully
                ? acquisition.Result
                : acquisition.AsTask().GetAwaiter().GetResult();
            switch (acquired)
            {
                case HostingError error:
                    AppTraceTiming.Record(trace, "runtime", "instance", startStamp, "error");
                    return new AppWasmExecutionResult(error, Stopwatch.GetElapsedTime(wallStart), processor);
                case AppManagedInstanceLease ready:
                    lease = ready;
                    break;
            }

            AppTraceTiming.Record(trace, "runtime", "instance", startStamp, lease!.WasHit ? "hit" : "start");
            remaining = invocation.Deadline - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero || callerToken.IsCancellationRequested)
            {
                return new AppWasmExecutionResult(new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired."), Stopwatch.GetElapsedTime(wallStart), processor);
            }

            if (!lease.Instance.HasExport(exportName))
            {
                healthy = true;
                countCall = false;
                outcome = new GuestFailure(GuestFault.MissingExport, $"Export '{exportName}' was not found.");
                return new AppWasmExecutionResult(outcome, Stopwatch.GetElapsedTime(wallStart), processor);
            }

            countCall = true;
            GuestResult guestResult;
            var input = AppInstanceFrames.InjectInstance(requestFrame, lease.Metadata);
            using var deadline = new CancellationTokenSource(remaining > MaxTimerDelay ? MaxTimerDelay : remaining, time);
            using var hostCalls = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);

            var runStamp = AppTraceTiming.Start(trace);
            var cpuStart = NativeMemoryTuning.GetCurrentThreadCpuTime();
            try
            {
                guestResult = lease.Instance.Invoke(exportName, input, invocation, hostCalls.Token);
            }
            catch (Exception error)
            {
                guestResult = new GuestFailure(GuestFault.Trap, error.Message);
            }
            finally
            {
                var cpuEnd = NativeMemoryTuning.GetCurrentThreadCpuTime();
                var cpuDelta = cpuEnd - cpuStart;
                processor = cpuDelta > TimeSpan.Zero ? cpuDelta : TimeSpan.Zero;
            }

            if (trace is not null)
            {
                var runOutcome = guestResult switch
                {
                    GuestOutput => "ok",
                    GuestFailure failure => failure.Fault.ToString().ToLowerInvariant(),
                };
                AppTraceTiming.Record(trace, "runtime", "guest_run", runStamp, runOutcome);
            }

            if (deadline.IsCancellationRequested)
            {
                return new AppWasmExecutionResult(new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired."), Stopwatch.GetElapsedTime(wallStart), processor);
            }

            if (callerToken.IsCancellationRequested)
            {
                outcome = new AppWasmCancelled();
                return new AppWasmExecutionResult(outcome, Stopwatch.GetElapsedTime(wallStart), processor);
            }

            (healthy, outcome) = guestResult switch
            {
                GuestOutput output => DecodeOutput(output),
                GuestFailure failure => (false, failure),
            };
        }
        catch (Exception error)
        {
            outcome = new GuestFailure(GuestFault.Trap, error.Message);
        }
        finally
        {
            if (lease is not null)
            {
                try
                {
                    lease.Return(healthy, countCall);
                }
                catch (Exception)
                {
                }
            }
        }

        return new AppWasmExecutionResult(outcome, Stopwatch.GetElapsedTime(wallStart), processor);
    }

    public async ValueTask DisposeAsync()
    {
        InitiateClose();
        await _stopped.Task.ConfigureAwait(false);
        _signal.Dispose();
    }

    public void Dispose()
    {
        InitiateClose();
        foreach (var thread in _threads)
        {
            if (thread.ManagedThreadId != Environment.CurrentManagedThreadId)
            {
                thread.Join();
            }
        }

        _signal.Dispose();
    }

    private void InitiateClose()
    {
        lock (_gate)
        {
            if (_closing)
            {
                return;
            }

            _closing = true;
        }

        _signal.Release(_threads.Length);
    }

    private void WorkerLoop()
    {
        NativeMemoryTuning.TryLowerCurrentThreadPriority(WorkerNiceness);
        try
        {
            while (true)
            {
                _signal.Wait();

                WorkItem? item;
                lock (_gate)
                {
                    if (_queue.Count > 0)
                    {
                        item = _queue.Dequeue();
                    }
                    else if (_closing)
                    {
                        return;
                    }
                    else
                    {
                        continue;
                    }
                }

                item.Execute();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _aliveThreads) == 0)
            {
                _stopped.TrySetResult();
            }
        }
    }

    private static (bool Healthy, AppWasmOutcome Outcome) DecodeOutput(GuestOutput output) =>
        AbiFrame.Read(output.Frame) switch
        {
            AbiMessage message => message.Body.Length > AppPlatformLimits.MaxResponseBytes
                ? (false, new GuestFailure(GuestFault.Malformed, "Response body exceeded the maximum allowed size."))
                : (true, new AppCallOutput(message.Meta, message.Body)),
            AbiMalformed malformed => (false, new GuestFailure(GuestFault.Malformed, malformed.Reason)),
        };

    private sealed class WorkItem(
        TimeProvider time,
        AppCachedModule cached,
        string exportName,
        byte[] requestFrame,
        AppInvocation invocation,
        Action onCleanup,
        CancellationToken callerToken)
    {
        private readonly TaskCompletionSource<AppWasmExecutionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AppWasmExecutionResult> Task => _completion.Task;

        public void Execute()
        {
            AppWasmExecutionResult result = new(HostingError.Failed(), TimeSpan.Zero, TimeSpan.Zero);
            try
            {
                result = ExecuteInline(
                    time,
                    cached,
                    exportName,
                    requestFrame,
                    invocation,
                    callerToken);
            }
            finally
            {
                try
                {
                    onCleanup();
                }
                catch (Exception)
                {
                }

                _completion.TrySetResult(result);
            }
        }
    }
}

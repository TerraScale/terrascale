namespace TerraScale.Hosting;

internal readonly record struct AppWasmCancelled;

internal readonly union AppWasmOutcome(AppCallOutput, GuestFailure, AppWasmCancelled, HostingError);

public sealed class AppWasmThreads : IAsyncDisposable, IDisposable
{
    public const int MinThreads = 8;
    public const int MaxThreads = 128;
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(30);

    private readonly TimeProvider _time;
    private readonly TimeSpan _cancelGrace;
    private readonly Thread[] _threads;
    private readonly Lock _gate = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _aliveThreads;
    private bool _closing;

    public AppWasmThreads(TimeProvider time, int threadCount = 0, TimeSpan? cancelGrace = null)
    {
        ArgumentNullException.ThrowIfNull(time);

        _time = time;
        _cancelGrace = cancelGrace ?? AppPlatformLimits.CancelGrace;
        if (_cancelGrace < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cancelGrace));
        }

        var count = threadCount > 0 ? threadCount : Math.Clamp(Environment.ProcessorCount * 2, MinThreads, MaxThreads);
        _aliveThreads = count;
        _threads = new Thread[count];

        for (var i = 0; i < count; i++)
        {
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"terrascale-wasm-{i}",
            };
            _threads[i] = thread;
            thread.Start();
        }
    }

    public int ThreadCount => _threads.Length;

    internal bool TryEnqueue(
        AppInstancePool pool,
        string exportName,
        byte[] requestFrame,
        AppInvocation invocation,
        Action retirePool,
        Action<GuestFailure>? onDetachedFault,
        Action onCleanup,
        CancellationToken callerToken,
        out Task<AppWasmOutcome> task)
    {
        var item = new WorkItem(
            _time,
            _cancelGrace,
            pool,
            exportName,
            requestFrame,
            invocation,
            retirePool,
            onDetachedFault,
            onCleanup,
            callerToken);

        lock (_gate)
        {
            if (_closing)
            {
                task = Task.FromResult<AppWasmOutcome>(HostingError.Busy());
                return false;
            }

            _queue.Enqueue(item);
        }

        _signal.Release();
        task = item.Task;
        return true;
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

    private sealed class WorkItem(
        TimeProvider time,
        TimeSpan cancelGrace,
        AppInstancePool pool,
        string exportName,
        byte[] requestFrame,
        AppInvocation invocation,
        Action retirePool,
        Action<GuestFailure>? onDetachedFault,
        Action onCleanup,
        CancellationToken callerToken)
    {
        private readonly TaskCompletionSource<AppWasmOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AppWasmOutcome> Task => _completion.Task;

        public void Execute()
        {
            AppWasmOutcome outcome = HostingError.Failed();
            AppInstanceLease? lease = null;
            var healthy = false;
            var countCall = false;
            var interrupted = false;

            try
            {
                if (callerToken.IsCancellationRequested)
                {
                    outcome = new AppWasmCancelled();
                    return;
                }

                var remaining = invocation.Deadline - time.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                {
                    outcome = new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired before execution.");
                    return;
                }

                try
                {
                    lease = pool.Rent();
                }
                catch (Exception error)
                {
                    outcome = new GuestFailure(GuestFault.Trap, error.Message);
                    return;
                }

                if (!lease.Instance.HasExport(exportName))
                {
                    healthy = true;
                    countCall = false;
                    outcome = new GuestFailure(GuestFault.MissingExport, $"Export '{exportName}' was not found.");
                    return;
                }

                countCall = true;
                GuestResult guestResult;
                using var hostCalls = new CancellationTokenSource();
                var guard = new ExecutionGuard(lease.Instance, hostCalls, retirePool);
                var deadlineDelay = remaining > MaxTimerDelay ? MaxTimerDelay : remaining;
                var interruptDelay = deadlineDelay > MaxTimerDelay - cancelGrace ? MaxTimerDelay : deadlineDelay + cancelGrace;
                using var deadlineTimer = time.CreateTimer(
                    static state => ((ExecutionGuard)state!).CancelHostCalls(),
                    guard,
                    deadlineDelay,
                    Timeout.InfiniteTimeSpan);
                using var interruptTimer = time.CreateTimer(
                    static state => ((ExecutionGuard)state!).TryInterrupt(),
                    guard,
                    interruptDelay,
                    Timeout.InfiniteTimeSpan);
                using var callerRegistration = callerToken.UnsafeRegister(
                    static state => ((ExecutionGuard)state!).CancelHostCalls(),
                    guard);

                try
                {
                    guestResult = lease.Instance.Invoke(exportName, requestFrame, invocation, hostCalls.Token);
                }
                catch (Exception error)
                {
                    guestResult = new GuestFailure(GuestFault.Trap, error.Message);
                }
                finally
                {
                    guard.MarkFinished();
                    interrupted = guard.WasInterrupted;
                }

                if (interrupted)
                {
                    var failure = new GuestFailure(GuestFault.Cancelled, "Invocation exceeded deadline and cancel grace period.");
                    outcome = failure;
                    if (callerToken.IsCancellationRequested && onDetachedFault is not null)
                    {
                        var log = onDetachedFault;
                        ThreadPool.UnsafeQueueUserWorkItem(static state => state.log(state.failure), (log, failure), preferLocal: false);
                    }

                    return;
                }

                if (callerToken.IsCancellationRequested)
                {
                    outcome = new AppWasmCancelled();
                    return;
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
                        pool.Return(lease, healthy && !interrupted, countCall);
                    }
                    catch (Exception)
                    {
                    }
                }

                try
                {
                    onCleanup();
                }
                catch (Exception)
                {
                }

                _completion.TrySetResult(outcome);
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
    }

    private sealed class ExecutionGuard(IAppInstance instance, CancellationTokenSource hostCalls, Action retirePool)
    {
        private readonly Lock _gate = new();
        private bool _finished;
        private bool _interrupted;

        public bool WasInterrupted => Volatile.Read(ref _interrupted);

        public void CancelHostCalls()
        {
            lock (_gate)
            {
                if (_finished)
                {
                    return;
                }

                hostCalls.Cancel();
            }
        }

        public void TryInterrupt()
        {
            lock (_gate)
            {
                if (_finished || _interrupted)
                {
                    return;
                }

                _interrupted = true;
                try
                {
                    instance.Interrupt();
                }
                catch (Exception)
                {
                }
            }

            try
            {
                retirePool();
            }
            catch (Exception)
            {
            }
        }

        public void MarkFinished()
        {
            lock (_gate)
            {
                _finished = true;
            }
        }
    }
}

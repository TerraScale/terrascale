namespace TerraScale.Hosting;

public sealed partial class AppExecutor
{
    public ValueTask<AppCallResult> InvokeNestedAsync(
        AppInvocation invocation,
        AppModuleSource source,
        AppCall call,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(InvokeNested(invocation, source, call, null, cancellationToken));

    public AppCallResult InvokeNested(
        AppInvocation invocation,
        AppModuleSource source,
        AppCall call,
        Action<TimeSpan>? onProcessor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(call);

        if (cancellationToken.IsCancellationRequested)
        {
            return TimeoutError();
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return HostingError.Busy();
        }

        if (invocation.Caller is null)
        {
            return HostingError.Invalid("A nested application call requires a caller invocation.");
        }

        if (invocation.Depth > AppPlatformLimits.MaxCallDepth)
        {
            return new HostingError(429, "app_call_depth_exceeded", "Maximum nested application call depth exceeded.");
        }

        if (string.IsNullOrWhiteSpace(call.Export))
        {
            return HostingError.Invalid("The application export name is invalid.");
        }

        if (call.Body.Length > AppPlatformLimits.MaxRequestBytes)
        {
            return HostingError.Invalid("The application request body is too large.");
        }

        var remaining = invocation.Deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return TimeoutError();
        }

        byte[] requestFrame;
        try
        {
            requestFrame = AbiFrame.Write(source.Manifest.Wire, call.Meta, call.Body);
        }
        catch (ArgumentException)
        {
            return HostingError.Invalid("The application request is invalid.");
        }

        var ownsPerApp = false;
        if (!IsInCallerChain(invocation.Caller, source.Key))
        {
            var concurrencyLimit = Math.Max(1, source.Manifest.Limits.Concurrency);
            var perAppWait = remaining < _maxWait ? remaining : _maxWait;
            bool entered;
            try
            {
                entered = AwaitInline(_perAppGate.EnterAsync(source.Key, concurrencyLimit, perAppWait, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return TimeoutError();
            }

            if (!entered)
            {
                return invocation.Deadline <= _time.GetUtcNow() ? TimeoutError() : HostingError.Busy();
            }

            ownsPerApp = true;
        }

        AppCachedModule? cached = null;
        AppMemoryBudget.MemoryLease? memoryLease = null;
        try
        {
            AppCachedModuleResult acquired;
            try
            {
                acquired = AwaitInline(_cache.AcquireAsync(source, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return TimeoutError();
            }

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

            if (invocation.Deadline <= _time.GetUtcNow() || cancellationToken.IsCancellationRequested)
            {
                return TimeoutError();
            }

            var memCharge = AppMemoryBudget.EstimateExecutionBytes(source.Manifest.Limits.MemoryMb);
            try
            {
                memoryLease = AwaitInline(_memoryBudget.AcquireExecutionAsync(memCharge, TimeSpan.Zero, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return TimeoutError();
            }

            if (memoryLease is null)
            {
                return HostingError.Busy();
            }

            var exec = AppWasmThreads.ExecuteInline(
                _time,
                cached,
                call.Export,
                requestFrame,
                invocation,
                cancellationToken);

            return exec.Outcome switch
            {
                AppCallOutput or GuestFailure or HostingError =>
                    CompleteExecution(invocation, call.Export, requestFrame.Length, exec, onProcessor, cancellationToken),
                AppWasmCancelled => CompleteNestedTimeout(invocation, call.Export, requestFrame.Length, exec, onProcessor),
            };
        }
        finally
        {
            memoryLease?.Dispose();
            cached?.Release();
            if (ownsPerApp)
            {
                _perAppGate.Exit(source.Key);
            }
        }
    }

    private HostingError CompleteNestedTimeout(
        AppInvocation invocation,
        string exportName,
        int requestBytes,
        AppWasmExecutionResult exec,
        Action<TimeSpan>? onProcessor)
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

        ReportMetrics(new AppExecutionMetrics(
            invocation,
            exportName,
            exec.Duration,
            exec.Processor,
            requestBytes,
            0,
            false,
            GuestFault.Cancelled,
            "app_timeout"));
        return TimeoutError();
    }

    private static bool IsInCallerChain(AppInvocation? caller, AppKey target)
    {
        for (var current = caller; current is not null; current = current.Caller)
        {
            if (current.Key == target)
            {
                return true;
            }
        }

        return false;
    }

    private static T AwaitInline<T>(ValueTask<T> task) =>
        task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
}

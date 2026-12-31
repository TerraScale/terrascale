using System.Runtime.InteropServices;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public interface IWasmInstanceMemoryControl
{
    long LinearMemoryBytes { get; }

    long MemoryLimitBytes { get; }

    void UpdateMemoryLimit(long memoryBytes);

    void HintIdle();
}

public sealed partial class WasmtimeInstance : IAppInstance, IWasmInstanceMemoryControl
{
    private const int MadviseDontNeed = 4;
    private const int MadviseCold = 20;

    private static readonly ulong OsPageSize = (ulong)Math.Max(4096, Environment.SystemPageSize);

    private readonly Lock gate = new();
    private readonly WasmtimeModule owner;
    private readonly WasmtimeStoreHandle store;
    private readonly nint context;
    private readonly WasmtimeNativeInstance nativeInstance;
    private readonly WasmStoreState state;
    private readonly long initialMemoryBytes;
    private readonly Dictionary<string, WasmtimeFunc> exportCache = new(StringComparer.Ordinal);
    private long configuredMemoryLimitBytes;
    private long lastObservedMemoryBytes;
    private bool inFlight;
    private bool interrupted;
    private bool disposeRequested;
    private bool disposed;

    internal WasmtimeInstance(
        WasmtimeModule owner,
        WasmtimeStoreHandle store,
        nint context,
        WasmtimeNativeInstance nativeInstance,
        WasmStoreState state,
        long memoryLimitBytes,
        long initialMemoryBytes,
        long currentMemoryBytes)
    {
        this.owner = owner;
        this.store = store;
        this.context = context;
        this.nativeInstance = nativeInstance;
        this.state = state;
        configuredMemoryLimitBytes = memoryLimitBytes;
        this.initialMemoryBytes = initialMemoryBytes;
        lastObservedMemoryBytes = currentMemoryBytes;
    }

    internal long ReservedHeapBytes => owner.UsesExceptions ? MemoryLimitBytes / 2 : 0;

    public unsafe long LinearMemoryBytes
    {
        get
        {
            lock (gate)
            {
                if (disposeRequested || disposed)
                {
                    return 0;
                }

                if (inFlight)
                {
                    return Volatile.Read(ref lastObservedMemoryBytes);
                }

                if (state.TryGetMemory(context, out _, out var size))
                {
                    var current = (long)size;
                    Volatile.Write(ref lastObservedMemoryBytes, current);
                    return current;
                }

                return Volatile.Read(ref lastObservedMemoryBytes);
            }
        }
    }

    public long MemoryLimitBytes => Volatile.Read(ref configuredMemoryLimitBytes);

    public void UpdateMemoryLimit(long memoryBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryBytes);

        lock (gate)
        {
            if (disposeRequested || disposed || inFlight)
            {
                return;
            }

            if (configuredMemoryLimitBytes == memoryBytes)
            {
                return;
            }

            WasmtimeNative.StoreLimiter(
                store.DangerousGetHandle(),
                owner.PerMemoryLimit(memoryBytes),
                WasmtimeModule.MaxTableElements,
                WasmtimeModule.MaxStoreInstances,
                WasmtimeModule.MaxStoreTables,
                WasmtimeModule.MaxStoreMemories);
            Volatile.Write(ref configuredMemoryLimitBytes, memoryBytes);
        }
    }

    public unsafe void HintIdle()
    {
        lock (gate)
        {
            if (disposeRequested || disposed || inFlight)
            {
                return;
            }

            state.ReleaseIdleManagedBuffers();

            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            if (!state.TryGetMemory(context, out var memData, out var memSize) || memData is null || memSize == 0)
            {
                return;
            }

            Volatile.Write(ref lastObservedMemoryBytes, (long)memSize);

            var pageSize = OsPageSize;
            var baseAddr = (ulong)memData;
            if ((baseAddr & (pageSize - 1)) != 0)
            {
                return;
            }

            var alignedInitial = AlignUp((ulong)Math.Max(0L, initialMemoryBytes), pageSize);
            var coldPrefix = Math.Min(alignedInitial, memSize) & ~(pageSize - 1);
            if (coldPrefix > 0)
            {
                _ = Madvise((nint)memData, (nuint)coldPrefix, MadviseCold);
            }

            var scanOffset = coldPrefix;
            var alignedEnd = memSize & ~(pageSize - 1);
            var pageSizeInt = (int)pageSize;

            while (scanOffset < alignedEnd)
            {
                var isZero = IsAllZeroPage(memData + scanOffset, pageSizeInt);
                var runStart = scanOffset;
                scanOffset += pageSize;

                while (scanOffset < alignedEnd && IsAllZeroPage(memData + scanOffset, pageSizeInt) == isZero)
                {
                    scanOffset += pageSize;
                }

                var runLen = scanOffset - runStart;
                var advice = isZero ? MadviseDontNeed : MadviseCold;
                _ = Madvise((nint)(memData + runStart), (nuint)runLen, advice);
            }
        }

        NativeMemoryTuning.TryTrim();
    }

    public bool HasExport(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        lock (gate)
        {
            if (disposeRequested || disposed || inFlight)
            {
                return false;
            }

            return owner.HasHandlerExport(name);
        }
    }

    public unsafe GuestResult Invoke(string exportName, ReadOnlySpan<byte> frame, AppInvocation invocation, CancellationToken hostCalls)
    {
        ArgumentException.ThrowIfNullOrEmpty(exportName);
        ArgumentNullException.ThrowIfNull(invocation);

        lock (gate)
        {
            if (disposeRequested || disposed)
            {
                return new GuestFailure(GuestFault.Cancelled, "The application instance was disposed.");
            }

            if (interrupted)
            {
                return new GuestFailure(GuestFault.Cancelled, "The application call was interrupted.");
            }

            if (inFlight)
            {
                return new GuestFailure(GuestFault.Trap, "The application instance is already executing a call.");
            }

            if (!owner.HasHandlerExport(exportName))
            {
                return new GuestFailure(GuestFault.MissingExport, $"Export '{exportName}' was not found.");
            }

            var requestedMemoryBytes = (long)invocation.Manifest.Limits.MemoryMb * 1024L * 1024L;
            if (requestedMemoryBytes > 0 && requestedMemoryBytes != configuredMemoryLimitBytes)
            {
                WasmtimeNative.StoreLimiter(
                    store.DangerousGetHandle(),
                    owner.PerMemoryLimit(requestedMemoryBytes),
                    WasmtimeModule.MaxTableElements,
                    WasmtimeModule.MaxStoreInstances,
                    WasmtimeModule.MaxStoreTables,
                    WasmtimeModule.MaxStoreMemories);
                Volatile.Write(ref configuredMemoryLimitBytes, requestedMemoryBytes);
            }

            inFlight = true;
        }

        try
        {
            if (hostCalls.IsCancellationRequested)
            {
                return new GuestFailure(GuestFault.Cancelled, "The application call was cancelled.");
            }

            var remaining = invocation.Deadline - owner.Time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired before execution.");
            }

            if (!TryGetExportFunc(exportName, out var func))
            {
                return new GuestFailure(GuestFault.MissingExport, $"Export '{exportName}' was not found.");
            }

            fixed (byte* framePtr = frame)
            {
                state.BeginCall(invocation, (nint)framePtr, frame.Length, remaining, hostCalls);
                try
                {
                    WasmtimeNative.ContextSetEpochDeadline(context, 1);

                    WasmtimeValRaw argAndResult = default;

                    var err = WasmtimeNative.FuncCallUnchecked(context, in func, &argAndResult, 1, out var trap);
                    state.FlushLogBuffers();

                    if (state.TryGetMemory(context, out _, out var postSize))
                    {
                        Volatile.Write(ref lastObservedMemoryBytes, (long)postSize);
                    }

                    if (state.IsFloodAborted)
                    {
                        if (err != 0)
                        {
                            WasmtimeNative.ErrorDelete(err);
                        }

                        if (trap != 0)
                        {
                            WasmtimeNative.TrapDelete(trap);
                        }

                        return new GuestFailure(GuestFault.Reported, "The application exceeded the host call limit.");
                    }

                    if (err != 0)
                    {
                        if (state.HostTrapFault is { } errHostFault)
                        {
                            return WasmtimeFaults.FromError(err, errHostFault, state.HostTrapMessage);
                        }

                        if (state.IsEpochAborted || WasInterrupted() || hostCalls.IsCancellationRequested)
                        {
                            var reason = hostCalls.IsCancellationRequested
                                ? "The application call was cancelled."
                                : WasInterrupted()
                                    ? "The application call was interrupted."
                                    : "The application did not finish before the deadline.";
                            return WasmtimeFaults.FromError(err, GuestFault.Cancelled, reason);
                        }

                        return WasmtimeFaults.FromError(err);
                    }

                    if (trap != 0)
                    {
                        if (state.ProcExitCode is { } exitCode)
                        {
                            var exitMessage = !string.IsNullOrEmpty(state.ErrorText)
                                ? state.ErrorText
                                : $"The application exited with status {exitCode}.";
                            return WasmtimeFaults.FromTrap(trap, GuestFault.Reported, exitMessage);
                        }

                        if (state.HostTrapFault is { } hostFault)
                        {
                            return WasmtimeFaults.FromTrap(trap, hostFault, state.HostTrapMessage);
                        }

                        if (state.IsEpochAborted || WasInterrupted() || hostCalls.IsCancellationRequested)
                        {
                            var reason = hostCalls.IsCancellationRequested
                                ? "The application call was cancelled."
                                : WasInterrupted()
                                    ? "The application call was interrupted."
                                    : "The application did not finish before the deadline.";
                            return WasmtimeFaults.FromTrap(trap, GuestFault.Cancelled, reason);
                        }

                        if (owner.UsesExceptions && WasmtimeNative.ContextHasException(context))
                        {
                            Dispose();
                            return WasmtimeFaults.FromTrap(trap, GuestFault.Trap, "The application threw an uncaught exception.") with { UncaughtException = true };
                        }

                        return WasmtimeFaults.FromTrap(trap);
                    }

                    var returnCode = argAndResult.I32;
                    if (returnCode != 0)
                    {
                        var message = !string.IsNullOrEmpty(state.ErrorText)
                            ? state.ErrorText
                            : $"The application returned error code {returnCode}.";
                        return new GuestFailure(GuestFault.Reported, WasmtimeFaults.Truncate(message));
                    }

                    var output = state.OutputFrame;
                    if (output is null || output.Length == 0)
                    {
                        return new GuestFailure(GuestFault.Malformed, "The application returned an empty response.");
                    }

                    return new GuestOutput(output);
                }
                finally
                {
                    state.EndCall();
                }
            }
        }
        catch (Exception ex)
        {
            return new GuestFailure(GuestFault.Trap, WasmtimeFaults.Truncate(ex.Message));
        }
        finally
        {
            bool shouldDisposeNow;
            lock (gate)
            {
                inFlight = false;
                shouldDisposeNow = disposeRequested && !disposed;
                if (shouldDisposeNow)
                {
                    disposed = true;
                }
            }

            if (shouldDisposeNow)
            {
                DisposeNative();
            }
        }
    }

    public void Interrupt()
    {
        lock (gate)
        {
            if (disposed || interrupted)
            {
                return;
            }

            interrupted = true;
        }

        state.MarkInterrupted();
    }

    public void Dispose()
    {
        bool shouldDisposeNow;
        lock (gate)
        {
            if (disposeRequested || disposed)
            {
                return;
            }

            disposeRequested = true;
            if (inFlight)
            {
                shouldDisposeNow = false;
            }
            else
            {
                disposed = true;
                shouldDisposeNow = true;
            }
        }

        if (shouldDisposeNow)
        {
            DisposeNative();
        }
    }

    private bool WasInterrupted()
    {
        lock (gate)
        {
            return interrupted;
        }
    }

    private unsafe bool TryGetExportFunc(string exportName, out WasmtimeFunc func)
    {
        if (exportCache.TryGetValue(exportName, out func))
        {
            return true;
        }

        var nameBytes = Encoding.UTF8.GetBytes(exportName);
        WasmtimeExtern ext;
        fixed (byte* ptr = nameBytes)
        {
            if (!WasmtimeNative.InstanceExportGet(context, in nativeInstance, ptr, (nuint)nameBytes.Length, out ext)
                || ext.Kind != WasmtimeConstants.ExternFunc)
            {
                return false;
            }
        }

        func = ext.Of.Func;
        WasmtimeNative.ExternDelete(ref ext);
        exportCache[exportName] = func;
        return true;
    }

    private void DisposeNative()
    {
        store.Dispose();
        state.Dispose();
        owner.ReleaseInstance();
    }

    private static ulong AlignUp(ulong value, ulong alignment) =>
        (value + alignment - 1) & ~(alignment - 1);

    private static unsafe bool IsAllZeroPage(byte* page, int pageSize) =>
        new ReadOnlySpan<byte>(page, pageSize).IndexOfAnyExcept((byte)0) < 0;

    [LibraryImport("libc", EntryPoint = "madvise")]
    private static partial int Madvise(nint addr, nuint length, int advice);
}

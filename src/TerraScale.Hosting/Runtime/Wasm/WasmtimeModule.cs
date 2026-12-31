using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public sealed class WasmtimeModule : IAppModule
{
    internal bool UsesExceptions => owner.Engine.UsesExceptions;

    internal long PerMemoryLimit(long bytes) => UsesExceptions ? bytes / 2 : bytes;

    internal const long MaxTableElements = 100_000;
    internal const long MaxStoreInstances = 2;
    internal const long MaxStoreTables = 16;
    internal const long MaxStoreMemories = 1;
    private static readonly TimeSpan InitTimeout = TimeSpan.FromSeconds(5);

    private static ReadOnlySpan<byte> MemoryExportName => "memory"u8;

    private readonly Lock gate = new();
    private readonly WasmtimeModules owner;
    private readonly WasmtimeModuleHandle moduleHandle;
    private readonly WasmtimeInstancePreHandle instancePre;
    private readonly AppManifestLimits limits;
    private readonly FrozenSet<string> handlerExports;
    private readonly string? initExportName;
    private readonly TimeProvider time;
    private readonly IAppHostModule? logModule;
    private int activeRefs = 1;
    private bool moduleDisposed;

    internal WasmtimeModule(
        WasmtimeModules owner,
        WasmtimeModuleHandle moduleHandle,
        WasmtimeInstancePreHandle instancePre,
        AppManifestLimits limits,
        FrozenSet<string> handlerExports,
        string? initExportName,
        TimeProvider time,
        IAppHostModule? logModule)
    {
        this.owner = owner;
        this.moduleHandle = moduleHandle;
        this.instancePre = instancePre;
        this.limits = limits;
        this.handlerExports = handlerExports;
        this.initExportName = initExportName;
        this.time = time;
        this.logModule = logModule;
    }

    internal TimeProvider Time => time;

    internal bool HasHandlerExport(string name) => handlerExports.Contains(name);

    public unsafe IAppInstance CreateInstance()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(moduleDisposed, this);
            activeRefs++;
        }

        WasmStoreState? storeState = null;
        WasmtimeStoreHandle? storeHandle = null;
        try
        {
            storeState = new WasmStoreState(time, logModule);
            var engineHandle = owner.Engine.Handle;
            var addedEngine = false;
            var addedPre = false;
            nint storePtr = 0;
            try
            {
                engineHandle.DangerousAddRef(ref addedEngine);
                instancePre.DangerousAddRef(ref addedPre);

                storePtr = WasmtimeNative.StoreNew(
                    engineHandle.DangerousGetHandle(),
                    storeState.HandlePointer,
                    null);
                if (storePtr == 0)
                {
                    throw new InvalidOperationException("Failed to create Wasmtime store.");
                }

                storeHandle = new WasmtimeStoreHandle(storePtr);
                storePtr = 0;

                var rawStore = storeHandle.DangerousGetHandle();
                var memoryBytes = (long)limits.MemoryMb * 1024L * 1024L;
                WasmtimeNative.StoreLimiter(
                    rawStore,
                    PerMemoryLimit(memoryBytes),
                    MaxTableElements,
                    MaxStoreInstances,
                    MaxStoreTables,
                    MaxStoreMemories);
                WasmtimeNative.StoreEpochDeadlineCallback(
                    rawStore,
                    &OnEpochDeadline,
                    storeState.HandlePointer,
                    null);

                var ctx = WasmtimeNative.StoreContext(rawStore);
                storeState.BeginInit(InitTimeout);
                WasmtimeNative.ContextSetEpochDeadline(ctx, 1);

                var err = WasmtimeNative.InstancePreInstantiate(
                    instancePre.DangerousGetHandle(),
                    ctx,
                    out var instance,
                    out var trap);
                if (err != 0)
                {
                    var failure = WasmtimeFaults.FromError(err);
                    throw new InvalidOperationException(failure.Message);
                }

                if (trap != 0)
                {
                    var failure = WasmtimeFaults.FromTrap(trap);
                    throw new InvalidOperationException(failure.Message);
                }

                WasmtimeExtern memExt;
                fixed (byte* memNamePtr = MemoryExportName)
                {
                    if (!WasmtimeNative.InstanceExportGet(ctx, in instance, memNamePtr, (nuint)MemoryExportName.Length, out memExt)
                        || memExt.Kind != WasmtimeConstants.ExternMemory)
                    {
                        throw new InvalidOperationException("The application module does not export linear memory 'memory'.");
                    }
                }

                var memory = memExt.Of.Memory;
                WasmtimeNative.ExternDelete(ref memExt);
                storeState.SetMemory(memory);

                var initialMemoryBytes = (long)WasmtimeNative.MemoryDataSize(ctx, in memory);

                if (initExportName is not null)
                {
                    RunInitExport(ctx, in instance, initExportName, storeState);
                }

                var currentMemoryBytes = (long)WasmtimeNative.MemoryDataSize(ctx, in memory);

                var result = new WasmtimeInstance(
                    this,
                    storeHandle,
                    ctx,
                    instance,
                    storeState,
                    memoryBytes,
                    initialMemoryBytes,
                    currentMemoryBytes);
                storeHandle = null;
                storeState = null;
                return result;
            }
            finally
            {
                if (storePtr != 0)
                {
                    WasmtimeNative.StoreDelete(storePtr);
                }

                if (addedPre)
                {
                    instancePre.DangerousRelease();
                }

                if (addedEngine)
                {
                    engineHandle.DangerousRelease();
                }
            }
        }
        catch
        {
            storeHandle?.Dispose();
            storeState?.Dispose();
            ReleaseReference();
            throw;
        }
    }

    internal void ReleaseInstance() => ReleaseReference();

    public void Dispose()
    {
        bool shouldRelease;
        lock (gate)
        {
            if (moduleDisposed)
            {
                return;
            }

            moduleDisposed = true;
            shouldRelease = true;
        }

        if (shouldRelease)
        {
            ReleaseReference();
        }
    }

    private void ReleaseReference()
    {
        bool disposeNative;
        lock (gate)
        {
            activeRefs--;
            disposeNative = activeRefs == 0;
        }

        if (disposeNative)
        {
            instancePre.Dispose();
            moduleHandle.Dispose();
            owner.ReleaseReference();
        }
    }

    private static unsafe void RunInitExport(
        nint ctx,
        in WasmtimeNativeInstance instance,
        string exportName,
        WasmStoreState state)
    {
        var nameBytes = Encoding.UTF8.GetBytes(exportName);
        WasmtimeExtern ext;
        fixed (byte* ptr = nameBytes)
        {
            if (!WasmtimeNative.InstanceExportGet(ctx, in instance, ptr, (nuint)nameBytes.Length, out ext)
                || ext.Kind != WasmtimeConstants.ExternFunc)
            {
                throw new InvalidOperationException($"Initialization export '{exportName}' was not found.");
            }
        }

        var fn = ext.Of.Func;
        WasmtimeNative.ExternDelete(ref ext);

        WasmtimeNative.ContextSetEpochDeadline(ctx, 1);
        var err = WasmtimeNative.FuncCallUnchecked(ctx, in fn, null, 0, out var trap);
        if (err != 0)
        {
            var failure = WasmtimeFaults.FromError(err);
            throw new InvalidOperationException($"Initialization export '{exportName}' failed: {failure.Message}");
        }

        if (trap != 0)
        {
            var failure = WasmtimeFaults.FromTrap(trap, state.HostTrapFault, state.HostTrapMessage);
            throw new InvalidOperationException($"Initialization export '{exportName}' trapped: {failure.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe nint OnEpochDeadline(
        nint context,
        nint data,
        ulong* epochDeadlineDelta,
        byte* updateKind)
    {
        try
        {
            var state = WasmStoreState.FromPointer(data);
            if (state is null)
            {
                return WasmtimeNative.ErrorNew("epoch deadline exceeded");
            }

            if (state.IsInterrupted
                || state.IsFloodAborted
                || state.HostCalls.IsCancellationRequested
                || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp)
            {
                state.MarkEpochAborted();
                return WasmtimeNative.ErrorNew("epoch deadline exceeded");
            }

            *epochDeadlineDelta = 1;
            *updateKind = WasmtimeConstants.UpdateDeadlineContinue;
            return 0;
        }
        catch
        {
            return WasmtimeNative.ErrorNew("epoch deadline callback failed");
        }
    }
}

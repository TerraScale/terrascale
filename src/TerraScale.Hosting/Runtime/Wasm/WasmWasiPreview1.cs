using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

internal static unsafe class WasmWasiPreview1
{
    public const string ModuleName = "wasi_snapshot_preview1";

    private const int ErrnoSuccess = 0;
    private const int ErrnoBadf = 8;
    private const int ErrnoInval = 28;
    private const int ErrnoNosys = 52;

    private const int ClockRealtime = 0;
    private const int ClockMonotonic = 1;
    private const int ClockProcessCpuTime = 2;
    private const int ClockThreadCpuTime = 3;

    private const byte EventTypeClock = 0;
    private const byte EventTypeFdRead = 1;
    private const byte EventTypeFdWrite = 2;
    private const ushort SubClockAbstime = 1;
    private const int SubscriptionSize = 48;
    private const int EventSize = 32;
    private const int RandomChunkBytes = 64 * 1024;

    private static readonly double StopwatchTicksToNs = 1_000_000_000.0 / Stopwatch.Frequency;
    private static readonly double StopwatchTicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly bool IsNanosecondStopwatch = Stopwatch.Frequency == 1_000_000_000L;

    private static ReadOnlySpan<byte> ModUtf8 => "wasi_snapshot_preview1"u8;

    private static readonly byte[] I32 = [WasmtimeConstants.WasmValI32];
    private static readonly byte[] Empty = [];
    private static readonly byte[] P1I32 = [WasmtimeConstants.WasmValI32];
    private static readonly byte[] P2I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] P3I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] P4I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] P5I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] P6I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] P7I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] ClockTimeGetParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] FdAdviseParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] FdAllocateParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI64];
    private static readonly byte[] FdFilestatSetSizeParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64];
    private static readonly byte[] FdFilestatSetTimesParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] FdPreadParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] FdReaddirParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] FdSeekParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];
    private static readonly byte[] PathFilestatSetTimesParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32];
    private static readonly byte[] PathOpenParams = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI64, WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];

    public static HashSet<string> RegisterAll(nint linker)
    {
        var defined = new HashSet<string>(StringComparer.Ordinal);

        Define(linker, defined, "clock_time_get"u8, ClockTimeGetParams, I32, &ClockTimeGet);
        Define(linker, defined, "clock_res_get"u8, P2I32, I32, &ClockResGet);
        Define(linker, defined, "random_get"u8, P2I32, I32, &RandomGet);
        Define(linker, defined, "sched_yield"u8, Empty, I32, &SchedYield);
        Define(linker, defined, "proc_exit"u8, P1I32, Empty, &ProcExit);
        Define(linker, defined, "fd_write"u8, P4I32, I32, &FdWrite);
        Define(linker, defined, "poll_oneoff"u8, P4I32, I32, &PollOneoff);
        Define(linker, defined, "args_sizes_get"u8, P2I32, I32, &EmptySizesGet);
        Define(linker, defined, "args_get"u8, P2I32, I32, &ReturnSuccess);
        Define(linker, defined, "environ_sizes_get"u8, P2I32, I32, &EmptySizesGet);
        Define(linker, defined, "environ_get"u8, P2I32, I32, &ReturnSuccess);

        Define(linker, defined, "fd_advise"u8, FdAdviseParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_allocate"u8, FdAllocateParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_close"u8, P1I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_datasync"u8, P1I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_fdstat_get"u8, P2I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_fdstat_set_flags"u8, P2I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_fdstat_set_rights"u8, FdAllocateParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_filestat_get"u8, P2I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_filestat_set_size"u8, FdFilestatSetSizeParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_filestat_set_times"u8, FdFilestatSetTimesParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_pread"u8, FdPreadParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_prestat_get"u8, P2I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_prestat_dir_name"u8, P3I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_pwrite"u8, FdPreadParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_read"u8, P4I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_readdir"u8, FdReaddirParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_renumber"u8, P2I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_seek"u8, FdSeekParams, I32, &ReturnEbadf);
        Define(linker, defined, "fd_sync"u8, P1I32, I32, &ReturnEbadf);
        Define(linker, defined, "fd_tell"u8, P2I32, I32, &ReturnEbadf);

        Define(linker, defined, "path_create_directory"u8, P3I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_filestat_get"u8, P5I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_filestat_set_times"u8, PathFilestatSetTimesParams, I32, &ReturnEbadf);
        Define(linker, defined, "path_link"u8, P7I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_open"u8, PathOpenParams, I32, &ReturnEbadf);
        Define(linker, defined, "path_readlink"u8, P6I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_remove_directory"u8, P3I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_rename"u8, P6I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_symlink"u8, P5I32, I32, &ReturnEbadf);
        Define(linker, defined, "path_unlink_file"u8, P3I32, I32, &ReturnEbadf);

        Define(linker, defined, "proc_raise"u8, P1I32, I32, &ReturnEnosys);
        Define(linker, defined, "sock_accept"u8, P3I32, I32, &ReturnEnosys);
        Define(linker, defined, "sock_recv"u8, P6I32, I32, &ReturnEnosys);
        Define(linker, defined, "sock_send"u8, P5I32, I32, &ReturnEnosys);
        Define(linker, defined, "sock_shutdown"u8, P2I32, I32, &ReturnEnosys);

        return defined;
    }

    private static void Define(
        nint linker,
        HashSet<string> defined,
        ReadOnlySpan<byte> nameUtf8,
        ReadOnlySpan<byte> paramKinds,
        ReadOnlySpan<byte> resultKinds,
        delegate* unmanaged[Cdecl]<nint, nint, WasmtimeValRaw*, nuint, nint> callback)
    {
        if (!WasmtimeNative.TryDefineFuncUnchecked(linker, ModUtf8, nameUtf8, paramKinds, resultKinds, callback, 0, out var err))
        {
            throw new InvalidOperationException($"Failed to define WASI import '{System.Text.Encoding.UTF8.GetString(nameUtf8)}': {err}");
        }

        defined.Add(System.Text.Encoding.UTF8.GetString(nameUtf8));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ReturnSuccess(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        argsAndResults[0].I32 = ErrnoSuccess;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ReturnEbadf(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        argsAndResults[0].I32 = ErrnoBadf;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ReturnEnosys(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        argsAndResults[0].I32 = ErrnoNosys;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint EmptySizesGet(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var countPtr = (uint)argsAndResults[0].I32;
            var sizePtr = (uint)argsAndResults[1].I32;
            if (!state.TryGetMemorySlice(ctx, countPtr, 4, out var countSlice)
                || !state.TryGetMemorySlice(ctx, sizePtr, 4, out var sizeSlice))
            {
                state.RecordHostTrap(GuestFault.Malformed, "WASI pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("WASI pointer is outside guest memory."u8);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(countSlice, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(sizeSlice, 0);
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ClockTimeGet(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var clockId = argsAndResults[0].I32;
            var outPtr = (uint)argsAndResults[2].I32;
            if (!state.TryGetMemorySlice(ctx, outPtr, 8, out var outSlice))
            {
                state.RecordHostTrap(GuestFault.Malformed, "clock_time_get pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("clock_time_get pointer is outside guest memory."u8);
            }

            ulong value;
            switch (clockId)
            {
                case ClockRealtime:
                    value = GetRealtimeNanoseconds(state.Time);
                    break;
                case ClockMonotonic:
                    value = GetMonotonicNanoseconds();
                    break;
                case ClockProcessCpuTime:
                case ClockThreadCpuTime:
                    value = (ulong)Math.Max(0L, NativeMemoryTuning.GetCurrentThreadCpuTime().Ticks) * 100UL;
                    break;
                default:
                    argsAndResults[0].I32 = ErrnoInval;
                    return 0;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(outSlice, value);
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ClockResGet(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var clockId = argsAndResults[0].I32;
            var outPtr = (uint)argsAndResults[1].I32;
            if (!state.TryGetMemorySlice(ctx, outPtr, 8, out var outSlice))
            {
                state.RecordHostTrap(GuestFault.Malformed, "clock_res_get pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("clock_res_get pointer is outside guest memory."u8);
            }

            if (clockId is < ClockRealtime or > ClockThreadCpuTime)
            {
                argsAndResults[0].I32 = ErrnoInval;
                return 0;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(outSlice, 1000UL);
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint RandomGet(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var bufPtr = (uint)argsAndResults[0].I32;
            var bufLen = (uint)argsAndResults[1].I32;
            if (!state.TryGetMemorySlice(ctx, bufPtr, bufLen, out var target))
            {
                state.RecordHostTrap(GuestFault.Malformed, "random_get pointer or length is outside guest memory.");
                return WasmtimeNative.CreateTrap("random_get pointer or length is outside guest memory."u8);
            }

            var offset = 0;
            while (offset < target.Length)
            {
                if (state.IsInterrupted || state.HostCalls.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                var chunk = Math.Min(RandomChunkBytes, target.Length - offset);
                RandomNumberGenerator.Fill(target.Slice(offset, chunk));
                offset += chunk;
            }

            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint SchedYield(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is not null
                && (state.IsInterrupted || state.HostCalls.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp))
            {
                state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
            }

            Thread.Yield();
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ProcExit(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            var code = argsAndResults[0].I32;
            state?.RecordProcExit(code);
            return WasmtimeNative.CreateTrap("proc_exit"u8);
        }
        catch
        {
            return WasmtimeNative.CreateTrap("proc_exit"u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint FdWrite(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var fd = argsAndResults[0].I32;
            var iovsPtr = (uint)argsAndResults[1].I32;
            var iovsLen = (uint)argsAndResults[2].I32;
            var nwrittenPtr = (uint)argsAndResults[3].I32;

            if (fd is not (1 or 2))
            {
                argsAndResults[0].I32 = ErrnoBadf;
                return 0;
            }

            if (!state.TryGetMemory(ctx, out var memData, out var memSize))
            {
                state.RecordHostTrap(GuestFault.Malformed, "fd_write guest memory is unavailable.");
                return WasmtimeNative.CreateTrap("fd_write guest memory is unavailable."u8);
            }

            if ((ulong)nwrittenPtr + 4UL > memSize)
            {
                state.RecordHostTrap(GuestFault.Malformed, "fd_write nwritten pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("fd_write nwritten pointer is outside guest memory."u8);
            }

            var iovBytes = (ulong)iovsLen * 8UL;
            if ((ulong)iovsPtr + iovBytes > memSize)
            {
                state.RecordHostTrap(GuestFault.Malformed, "fd_write iovs pointer or length is outside guest memory.");
                return WasmtimeNative.CreateTrap("fd_write iovs pointer or length is outside guest memory."u8);
            }

            if (iovsLen > 1024)
            {
                argsAndResults[0].I32 = ErrnoInval;
                return 0;
            }

            ulong totalWritten = 0;
            for (uint i = 0; i < iovsLen; i++)
            {
                var entryOffset = (ulong)iovsPtr + (ulong)i * 8UL;
                var entrySpan = new ReadOnlySpan<byte>(memData + entryOffset, 8);
                var bufPtr = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan);
                var bufLen = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan.Slice(4, 4));

                if ((ulong)bufPtr + (ulong)bufLen > memSize)
                {
                    state.RecordHostTrap(GuestFault.Malformed, "fd_write buffer pointer or length is outside guest memory.");
                    return WasmtimeNative.CreateTrap("fd_write buffer pointer or length is outside guest memory."u8);
                }

                if (bufLen > 0)
                {
                    var slice = new ReadOnlySpan<byte>(memData + bufPtr, checked((int)bufLen));
                    while (!slice.IsEmpty && state.Invocation is { } current && current.LogLines <= AppPlatformLimits.MaxLogLines)
                    {
                        if (state.IsInterrupted || state.HostCalls.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp)
                        {
                            state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                            return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                        }

                        var count = Math.Min(slice.Length, 4096);
                        state.WriteStdStream(fd, slice[..count]);
                        slice = slice[count..];
                    }
                    totalWritten += bufLen;
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(
                new Span<byte>(memData + nwrittenPtr, 4),
                totalWritten > uint.MaxValue ? uint.MaxValue : (uint)totalWritten);
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint PollOneoff(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null)
            {
                return WasmtimeNative.CreateTrap("Missing Wasm store state."u8);
            }

            var inPtr = (uint)argsAndResults[0].I32;
            var outPtr = (uint)argsAndResults[1].I32;
            var nsubscriptions = (uint)argsAndResults[2].I32;
            var neventsPtr = (uint)argsAndResults[3].I32;

            if (!state.TryGetMemory(ctx, out var memData, out var memSize))
            {
                state.RecordHostTrap(GuestFault.Malformed, "poll_oneoff guest memory is unavailable.");
                return WasmtimeNative.CreateTrap("poll_oneoff guest memory is unavailable."u8);
            }

            if ((ulong)neventsPtr + 4UL > memSize)
            {
                state.RecordHostTrap(GuestFault.Malformed, "poll_oneoff nevents pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("poll_oneoff nevents pointer is outside guest memory."u8);
            }

            if (nsubscriptions == 0)
            {
                argsAndResults[0].I32 = ErrnoInval;
                return 0;
            }

            var inBytes = (ulong)nsubscriptions * SubscriptionSize;
            var outBytes = (ulong)nsubscriptions * EventSize;
            if ((ulong)inPtr + inBytes > memSize || (ulong)outPtr + outBytes > memSize)
            {
                state.RecordHostTrap(GuestFault.Malformed, "poll_oneoff buffer pointer or length is outside guest memory.");
                return WasmtimeNative.CreateTrap("poll_oneoff buffer pointer or length is outside guest memory."u8);
            }

            if (nsubscriptions > 1024)
            {
                argsAndResults[0].I32 = ErrnoInval;
                return 0;
            }

            var realtimeNow = GetRealtimeNanoseconds(state.Time);
            var monotonicNow = GetMonotonicNanoseconds();
            var delays = stackalloc ulong[(int)nsubscriptions];
            var userdatas = stackalloc ulong[(int)nsubscriptions];
            var minDelayNs = ulong.MaxValue;

            for (uint i = 0; i < nsubscriptions; i++)
            {
                if ((i & 63) == 0 && (state.IsInterrupted || state.HostCalls.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp))
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                var sub = new ReadOnlySpan<byte>(memData + inPtr + (ulong)i * SubscriptionSize, SubscriptionSize);
                var userdata = BinaryPrimitives.ReadUInt64LittleEndian(sub);
                var tag = sub[8];
                if (tag != EventTypeClock)
                {
                    argsAndResults[0].I32 = tag is EventTypeFdRead or EventTypeFdWrite ? ErrnoBadf : ErrnoInval;
                    return 0;
                }

                var clockId = BinaryPrimitives.ReadUInt32LittleEndian(sub.Slice(16, 4));
                if (clockId is not (ClockRealtime or ClockMonotonic))
                {
                    argsAndResults[0].I32 = ErrnoInval;
                    return 0;
                }

                var timeout = BinaryPrimitives.ReadUInt64LittleEndian(sub.Slice(24, 8));
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(40, 2));
                var nowNs = clockId == ClockRealtime ? realtimeNow : monotonicNow;
                var delayNs = (flags & SubClockAbstime) != 0
                    ? (timeout > nowNs ? timeout - nowNs : 0UL)
                    : timeout;

                userdatas[i] = userdata;
                delays[i] = delayNs;
                if (delayNs < minDelayNs)
                {
                    minDelayNs = delayNs;
                }
            }

            if (minDelayNs > 0)
            {
                if (state.IsInterrupted || state.HostCalls.IsCancellationRequested || state.IsFloodAborted)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                var nowTicks = Stopwatch.GetTimestamp();
                var remainingTicks = state.DeadlineTimestamp - nowTicks;
                if (remainingTicks <= 0)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "Invocation deadline expired during poll_oneoff.");
                    return WasmtimeNative.CreateTrap("Invocation deadline expired."u8);
                }

                var remainingMs = (long)(remainingTicks * StopwatchTicksToMs);
                var desiredMs = minDelayNs >= (ulong)long.MaxValue
                    ? long.MaxValue
                    : (long)((minDelayNs + 999_999UL) / 1_000_000UL);
                if (desiredMs <= 0)
                {
                    desiredMs = 1;
                }

                var clampedToDeadline = desiredMs > remainingMs;
                var waitMs = (int)Math.Clamp(clampedToDeadline ? remainingMs : desiredMs, 0L, int.MaxValue);

                var wakeEvent = state.GetOrCreateWakeEvent();
                using var reg = state.HostCalls.UnsafeRegister(static s => ((WasmStoreState)s!).SignalWake(), state);
                if (state.IsInterrupted || state.HostCalls.IsCancellationRequested || state.IsFloodAborted)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                if (waitMs > 0)
                {
                    _ = wakeEvent.Wait(waitMs);
                }

                if (state.IsInterrupted || state.HostCalls.IsCancellationRequested || state.IsFloodAborted)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                if (clampedToDeadline || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp)
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "Invocation deadline expired during poll_oneoff.");
                    return WasmtimeNative.CreateTrap("Invocation deadline expired."u8);
                }
            }

            if (!state.TryGetMemory(ctx, out memData, out memSize)
                || (ulong)outPtr + outBytes > memSize
                || (ulong)neventsPtr + 4UL > memSize)
            {
                state.RecordHostTrap(GuestFault.Malformed, "poll_oneoff output pointer is outside guest memory.");
                return WasmtimeNative.CreateTrap("poll_oneoff output pointer is outside guest memory."u8);
            }

            uint writtenEvents = 0;
            for (uint i = 0; i < nsubscriptions; i++)
            {
                if ((i & 63) == 0 && (state.IsInterrupted || state.HostCalls.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.DeadlineTimestamp))
                {
                    state.RecordHostTrap(GuestFault.Cancelled, "The application call was cancelled.");
                    return WasmtimeNative.CreateTrap("The application call was cancelled."u8);
                }

                if (delays[i] > minDelayNs)
                {
                    continue;
                }

                var ev = new Span<byte>(memData + outPtr + (ulong)writtenEvents * EventSize, EventSize);
                ev.Clear();
                BinaryPrimitives.WriteUInt64LittleEndian(ev, userdatas[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(ev.Slice(8, 2), ErrnoSuccess);
                ev[10] = EventTypeClock;
                writtenEvents++;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(memData + neventsPtr, 4), writtenEvents);
            argsAndResults[0].I32 = ErrnoSuccess;
            return 0;
        }
        catch
        {
            argsAndResults[0].I32 = ErrnoInval;
            return 0;
        }
    }

    private static ulong GetRealtimeNanoseconds(TimeProvider time)
    {
        var ticks = time.GetUtcNow().Ticks - DateTimeOffset.UnixEpoch.Ticks;
        return ticks <= 0 ? 0UL : (ulong)ticks * 100UL;
    }

    private static ulong GetMonotonicNanoseconds()
    {
        var ticks = Stopwatch.GetTimestamp();
        if (ticks <= 0)
        {
            return 0UL;
        }

        return IsNanosecondStopwatch ? (ulong)ticks : (ulong)(ticks * StopwatchTicksToNs);
    }
}

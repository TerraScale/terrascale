using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public sealed class HostResponseTooLargeException : Exception
{
    public static HostFailure Failure => HostFailure.Limit("Ask for fewer documents or use select to reduce the response size.");
}

internal sealed unsafe class WasmHostBridge : IDisposable
{
    public const string ModuleName = "terrascale";

    internal static readonly string[] StandardNames =
    [
        "ts_db",
        "ts_files",
        "ts_queues",
        "ts_jobs",
        "ts_auth",
        "ts_secrets",
        "ts_http_fetch",
        "ts_crypto",
        "ts_realtime",
        "ts_log",
        "ts_app_call",
        "ts_telemetry",
    ];

    private static ReadOnlySpan<byte> ModUtf8 => "terrascale"u8;
    private static readonly byte[] Empty = [];
    private static readonly byte[] P1I32 = [WasmtimeConstants.WasmValI32];
    private static readonly byte[] P2I32 = [WasmtimeConstants.WasmValI32, WasmtimeConstants.WasmValI32];

    private readonly WasmtimeLinkerHandle linker;
    private readonly List<GCHandle> slotHandles = [];
    private readonly HashSet<string> terrascaleImports = new(StringComparer.Ordinal);
    private readonly HashSet<string> wasiImports;
    private readonly IAppHostModule? logModule;
    private int disposed;

    public WasmHostBridge(WasmtimeEngine engine, IReadOnlyDictionary<string, IAppHostModule> modules)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(modules);

        modules.TryGetValue("ts_log", out logModule);

        var engineHandle = engine.Handle;
        var addedRef = false;
        nint linkerPtr = 0;
        try
        {
            engineHandle.DangerousAddRef(ref addedRef);
            linkerPtr = WasmtimeNative.LinkerNew(engineHandle.DangerousGetHandle());
            if (linkerPtr == 0)
            {
                throw new InvalidOperationException("Failed to create Wasmtime linker.");
            }

            linker = new WasmtimeLinkerHandle(linkerPtr);
        }
        catch
        {
            if (linkerPtr != 0)
            {
                WasmtimeNative.LinkerDelete(linkerPtr);
            }

            throw;
        }
        finally
        {
            if (addedRef)
            {
                engineHandle.DangerousRelease();
            }
        }

        try
        {
            var rawLinker = linker.DangerousGetHandle();
            DefineCore(rawLinker, "input_len"u8, Empty, P1I32, &InputLength);
            DefineCore(rawLinker, "input_read"u8, P1I32, Empty, &InputRead);
            DefineCore(rawLinker, "output_write"u8, P2I32, Empty, &OutputWrite);
            DefineCore(rawLinker, "error_write"u8, P2I32, Empty, &ErrorWrite);
            DefineCore(rawLinker, "response_read"u8, P1I32, Empty, &ResponseRead);

            var names = new List<string>(StandardNames.Length + modules.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in StandardNames)
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }

            foreach (var name in modules.Keys)
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }

            foreach (var name in names)
            {
                modules.TryGetValue(name, out var module);
                var maxCallBytes = string.Equals(name, "ts_files", StringComparison.Ordinal)
                    ? AppPlatformLimits.MaxFileCallBytes
                    : AppPlatformLimits.MaxHostCallBytes;
                var slot = new HostSlot(name, module, maxCallBytes);
                var handle = GCHandle.Alloc(slot, GCHandleType.Normal);
                slotHandles.Add(handle);

                var nameBytes = Encoding.UTF8.GetBytes(name);
                if (!WasmtimeNative.TryDefineFuncUnchecked(
                    rawLinker,
                    ModUtf8,
                    nameBytes,
                    P2I32,
                    P1I32,
                    &OnHostCall,
                    GCHandle.ToIntPtr(handle),
                    out var err))
                {
                    throw new InvalidOperationException($"Failed to define host import '{name}': {err}");
                }

                terrascaleImports.Add(name);
            }

            wasiImports = WasmWasiPreview1.RegisterAll(rawLinker);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public WasmtimeLinkerHandle Linker => linker;

    public IAppHostModule? LogModule => logModule;

    public bool IsSupportedImport(string moduleName, string fieldName) =>
        moduleName switch
        {
            ModuleName => terrascaleImports.Contains(fieldName),
            WasmWasiPreview1.ModuleName => wasiImports.Contains(fieldName),
            _ => false,
        };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        linker.Dispose();
        foreach (var handle in slotHandles)
        {
            if (handle.IsAllocated)
            {
                handle.Free();
            }
        }

        slotHandles.Clear();
    }

    private void DefineCore(
        nint rawLinker,
        ReadOnlySpan<byte> nameUtf8,
        ReadOnlySpan<byte> paramKinds,
        ReadOnlySpan<byte> resultKinds,
        delegate* unmanaged[Cdecl]<nint, nint, WasmtimeValRaw*, nuint, nint> callback)
    {
        if (!WasmtimeNative.TryDefineFuncUnchecked(rawLinker, ModUtf8, nameUtf8, paramKinds, resultKinds, callback, 0, out var err))
        {
            throw new InvalidOperationException($"Failed to define terrascale import '{Encoding.UTF8.GetString(nameUtf8)}': {err}");
        }

        terrascaleImports.Add(Encoding.UTF8.GetString(nameUtf8));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint InputLength(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state?.Invocation is null)
            {
                return TrapMalformed(state, "input_len is not available outside an invocation.");
            }

            argsAndResults[0].I32 = state.InputLen;
            return 0;
        }
        catch
        {
            return WasmtimeNative.CreateTrap("input_len failed."u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint InputRead(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null || state.Invocation is null)
            {
                return TrapMalformed(state, "input_read is not available outside an invocation.");
            }

            var ptr = (uint)argsAndResults[0].I32;
            var len = (uint)state.InputLen;
            if (!state.TryGetMemorySlice(ctx, ptr, len, out var dst))
            {
                return TrapMalformed(state, "input_read pointer is outside guest memory.");
            }

            if (len > 0 && state.InputPtr != 0)
            {
                new ReadOnlySpan<byte>((void*)state.InputPtr, (int)len).CopyTo(dst);
            }

            return 0;
        }
        catch
        {
            return WasmtimeNative.CreateTrap("input_read failed."u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OutputWrite(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null || state.Invocation is null)
            {
                return TrapMalformed(state, "output_write is not available outside an invocation.");
            }

            var ptr = (uint)argsAndResults[0].I32;
            var len = (uint)argsAndResults[1].I32;
            if (len > WasmStoreState.MaxOutputFrameBytes)
            {
                return TrapMalformed(state, "output_write length exceeds the maximum allowed size.");
            }

            if (!state.TryGetMemorySlice(ctx, ptr, len, out var src))
            {
                return TrapMalformed(state, "output_write pointer or length is outside guest memory.");
            }

            state.OutputFrame = len == 0 ? [] : src.ToArray();
            return 0;
        }
        catch
        {
            return WasmtimeNative.CreateTrap("output_write failed."u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ErrorWrite(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null || state.Invocation is null)
            {
                return TrapMalformed(state, "error_write is not available outside an invocation.");
            }

            var ptr = (uint)argsAndResults[0].I32;
            var len = (uint)argsAndResults[1].I32;
            if (!state.TryGetMemory(ctx, out var memData, out var memSize)
                || (ulong)ptr + (ulong)len > memSize)
            {
                return TrapMalformed(state, "error_write pointer or length is outside guest memory.");
            }

            if (len == 0)
            {
                state.ErrorText = string.Empty;
                return 0;
            }

            var copyLen = (int)Math.Min(len, (uint)(AppPlatformLimits.MaxErrorText + 4));
            var text = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(memData + ptr, copyLen));
            state.ErrorText = WasmtimeFaults.Truncate(AppSecretRedaction.Clean(state.Invocation, text));
            return 0;
        }
        catch
        {
            return WasmtimeNative.CreateTrap("error_write failed."u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ResponseRead(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            var state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            if (state is null || state.Invocation is null)
            {
                return TrapMalformed(state, "response_read is not available outside an invocation.");
            }

            var pending = state.PendingResponse;
            if (pending is null)
            {
                return TrapMalformed(state, "No host call response is available to read.");
            }

            state.PendingResponse = null;
            var ptr = (uint)argsAndResults[0].I32;
            if (!state.TryGetMemorySlice(ctx, ptr, (uint)pending.Length, out var dst))
            {
                return TrapMalformed(state, "response_read pointer is outside guest memory.");
            }

            if (pending.Length > 0)
            {
                pending.CopyTo(dst);
            }

            return 0;
        }
        catch
        {
            return WasmtimeNative.CreateTrap("response_read failed."u8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OnHostCall(nint env, nint caller, WasmtimeValRaw* argsAndResults, nuint numArgs)
    {
        AbiFormat responseFormat = AbiFormat.Json;
        WasmStoreState? state = null;
        try
        {
            var ctx = WasmtimeNative.CallerContext(caller);
            state = WasmStoreState.FromPointer(WasmtimeNative.ContextGetData(ctx));
            var slot = env != 0 ? GCHandle.FromIntPtr(env).Target as HostSlot : null;
            if (state is null || slot is null)
            {
                return WasmtimeNative.CreateTrap("Missing host call state."u8);
            }

            state.PendingResponse = null;

            if (state.Invocation is not { } invocation)
            {
                return TrapMalformed(state, "Host calls are not permitted during module initialization.");
            }

            if (state.IsFloodAborted)
            {
                return TrapFlood(state);
            }

            responseFormat = invocation.Manifest.Wire;
            var trace = invocation.Trace;
            var traceStart = AppTraceTiming.Start(trace);
            var ptr = (uint)argsAndResults[0].I32;
            var rawLen = (uint)argsAndResults[1].I32;

            if (!state.TryGetMemory(ctx, out var memData, out var memSize)
                || (ulong)ptr + (ulong)rawLen > memSize)
            {
                return TrapMalformed(state, "Host call pointer or length is outside guest memory.");
            }

            var maxAllowedRawLength = (uint)(slot.MaxCallBytes + AbiFrame.HeaderSize);
            if (rawLen > maxAllowedRawLength)
            {
                _ = invocation.TryCharge((int)maxAllowedRawLength);
                AppTraceTiming.Record(trace, slot.Name, "invalid", traceStart, "limit_exceeded");
                return WriteLimitResponse(state, argsAndResults, responseFormat, isSizeLimit: true);
            }

            if (!invocation.TryCharge((int)rawLen))
            {
                AppTraceTiming.Record(trace, slot.Name, "invalid", traceStart, "limit_exceeded");
                return WriteLimitResponse(state, argsAndResults, responseFormat, isSizeLimit: false);
            }

            var requestBytes = rawLen == 0
                ? []
                : new ReadOnlySpan<byte>(memData + ptr, (int)rawLen).ToArray();

            if (requestBytes.Length > 0)
            {
                responseFormat = requestBytes[0] switch
                {
                    (byte)AbiFormat.Json => AbiFormat.Json,
                    (byte)AbiFormat.MessagePack => AbiFormat.MessagePack,
                    _ => responseFormat,
                };
            }

            var readResult = AbiFrame.Read(requestBytes);
            AbiMessage? maybeMessage = readResult switch
            {
                AbiMessage valid => valid,
                AbiMalformed malformed => WriteMalformedResponse(state, argsAndResults, responseFormat, malformed),
            };
            if (maybeMessage is not { } message)
            {
                AppTraceTiming.Record(trace, slot.Name, "invalid", traceStart, "invalid_request");
                return 0;
            }

            responseFormat = message.Format;

            if (!message.Meta.TryGetProperty("op", out var opElement)
                || opElement.ValueKind != JsonValueKind.String
                || opElement.GetString() is not { Length: > 0 } op)
            {
                if (state.HostCalls.IsCancellationRequested)
                {
                    AppTraceTiming.Record(trace, slot.Name, "invalid", traceStart, "timeout");
                    SetResponse(state, argsAndResults, EncodeFailure(responseFormat, HostFailure.Timeout()));
                    return 0;
                }

                AppTraceTiming.Record(trace, slot.Name, "invalid", traceStart, "invalid_request");
                SetResponse(state, argsAndResults, EncodeFailure(responseFormat, HostFailure.Invalid("Host call meta must include a non-empty op.")));
                return 0;
            }

            if (state.HostCalls.IsCancellationRequested)
            {
                AppTraceTiming.Record(trace, slot.Name, op, traceStart, "timeout");
                SetResponse(state, argsAndResults, EncodeFailure(responseFormat, HostFailure.Timeout()));
                return 0;
            }

            if (invocation.Trigger == AppTrigger.Describe
                && !string.Equals(slot.Name, "ts_log", StringComparison.Ordinal))
            {
                AppTraceTiming.Record(trace, slot.Name, op, traceStart, "forbidden");
                SetResponse(
                    state,
                    argsAndResults,
                    EncodeFailure(responseFormat, HostFailure.Forbidden("Host calls other than ts_log are not allowed during describe_manifest.")));
                return 0;
            }

            if (invocation.Key.Preview is not null && slot.Name is not
                ("ts_db" or "ts_files" or "ts_log" or "ts_secrets" or "ts_crypto" or "ts_http_fetch" or "ts_jobs" or "ts_realtime"))
            {
                AppTraceTiming.Record(trace, slot.Name, op, traceStart, "forbidden");
                SetResponse(state, argsAndResults, EncodeFailure(responseFormat, HostFailure.Forbidden(slot.Name == "ts_auth" ? "App user sign-in is unavailable in previews." : "This operation is unavailable in previews.")));
                return 0;
            }

            if (slot.Module is null)
            {
                AppTraceTiming.Record(trace, slot.Name, op, traceStart, "unavailable");
                SetResponse(
                    state,
                    argsAndResults,
                    EncodeFailure(responseFormat, HostFailure.Unavailable("The requested host capability is unavailable.")));
                return 0;
            }

            HostCallResult callResult;
            try
            {
                var request = new HostRequest(op, message.Meta, message.Body);
                var vt = slot.Module.CallAsync(invocation, request, state.HostCalls);
                callResult = vt.IsCompletedSuccessfully
                    ? vt.Result
                    : vt.AsTask().GetAwaiter().GetResult();
            }
            catch (HostResponseTooLargeException)
            {
                callResult = HostResponseTooLargeException.Failure;
            }
            catch (OperationCanceledException) when (state.HostCalls.IsCancellationRequested)
            {
                callResult = HostFailure.Timeout();
            }
            catch
            {
                callResult = HostFailure.Internal();
            }

            if (trace is not null)
            {
                var outcome = callResult switch
                {
                    HostAnswer => "ok",
                    HostFailure failure => failure.Code,
                };
                AppTraceTiming.Record(trace, slot.Name, op, traceStart, outcome);
            }

            var responseFrame = callResult switch
            {
                HostAnswer answer => EncodeAnswerChecked(responseFormat, answer, slot.MaxCallBytes),
                HostFailure failure => EncodeFailure(responseFormat, failure),
            };

            SetResponse(state, argsAndResults, responseFrame);
            return 0;
        }
        catch
        {
            if (state is not null)
            {
                try
                {
                    SetResponse(state, argsAndResults, EncodeFailure(responseFormat, HostFailure.Internal()));
                    return 0;
                }
                catch
                {
                }
            }

            return WasmtimeNative.CreateTrap("Host call failed."u8);
        }
    }

    private static nint TrapMalformed(WasmStoreState? state, string message)
    {
        state?.RecordHostTrap(GuestFault.Malformed, message);
        return WasmtimeNative.CreateTrap(Encoding.UTF8.GetBytes(message));
    }

    private static nint TrapFlood(WasmStoreState state)
    {
        state.RecordHostTrap(GuestFault.Reported, "The application exceeded the host call limit.");
        return WasmtimeNative.CreateTrap("The application exceeded the host call limit."u8);
    }

    private static nint WriteLimitResponse(
        WasmStoreState state,
        WasmtimeValRaw* argsAndResults,
        AbiFormat format,
        bool isSizeLimit)
    {
        if (!state.TryRecordLimitRejection())
        {
            return TrapFlood(state);
        }

        var frame = state.GetOrCreateLimitFrame(format, isSizeLimit, CreateLimitFrame);
        SetResponse(state, argsAndResults, frame);
        return 0;
    }

    private static byte[] CreateLimitFrame(AbiFormat format, bool isSizeLimit)
    {
        var failure = isSizeLimit
            ? HostFailure.Limit("The host call exceeds the maximum size.")
            : HostFailure.Limit("The invocation host call limit was exceeded.");
        return EncodeFailure(format, failure);
    }

    private static AbiMessage? WriteMalformedResponse(
        WasmStoreState state,
        WasmtimeValRaw* argsAndResults,
        AbiFormat format,
        AbiMalformed malformed)
    {
        SetResponse(state, argsAndResults, EncodeFailure(format, HostFailure.Invalid(malformed.Reason)));
        return null;
    }

    private static void SetResponse(WasmStoreState state, WasmtimeValRaw* argsAndResults, byte[] frame)
    {
        state.PendingResponse = frame;
        argsAndResults[0].I32 = frame.Length;
    }

    private static byte[] EncodeAnswerChecked(AbiFormat format, HostAnswer answer, int maxCallBytes)
    {
        if (answer.Body.Length > maxCallBytes)
        {
            return EncodeFailure(format, HostFailure.Limit("The host call response exceeds the maximum size."));
        }

        byte[] frame;
        try
        {
            frame = format == AbiFormat.Json && !answer.ResultJson.IsEmpty && answer.Body.IsEmpty
                ? AbiFrame.WriteJsonAnswer(answer.ResultJson.Span)
                : EncodeAnswer(format, answer);
        }
        catch (HostResponseTooLargeException)
        {
            return EncodeFailure(format, HostResponseTooLargeException.Failure);
        }
        catch (ArgumentException ex) when (ex.ParamName == "meta")
        {
            return EncodeFailure(format, HostResponseTooLargeException.Failure);
        }
        if (frame.Length - AbiFrame.HeaderSize > maxCallBytes)
        {
            return EncodeFailure(format, HostFailure.Limit("The host call response exceeds the maximum size."));
        }

        return frame;
    }

    private static byte[] EncodeAnswer(AbiFormat format, HostAnswer answer)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok"u8, true);
            writer.WritePropertyName("result"u8);
            var result = answer.Result;
            if (result.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteNullValue();
            }
            else
            {
                result.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return AbiFrame.Write(format, doc.RootElement, answer.Body);
    }

    private static byte[] EncodeFailure(AbiFormat format, HostFailure failure)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok"u8, false);
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteString("code"u8, failure.Code);
            writer.WriteString("message"u8, WasmtimeFaults.Truncate(failure.Message));
            writer.WriteBoolean("retryable"u8, failure.Retryable);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return AbiFrame.Write(format, doc.RootElement, ReadOnlyMemory<byte>.Empty);
    }

    private sealed record HostSlot(string Name, IAppHostModule? Module, int MaxCallBytes);
}

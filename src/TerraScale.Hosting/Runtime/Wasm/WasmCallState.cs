using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

internal sealed unsafe class WasmStoreState : IDisposable
{
    public const int MaxRejectedHostCalls = 16;
    public const int MaxOutputFrameBytes = AppPlatformLimits.MaxResponseBytes + AppPlatformLimits.MaxMetaBytes + AbiFrame.HeaderSize;
    private const int MaxLineBufferBytes = 8192;

    private readonly TimeProvider time;
    private readonly IAppHostModule? logModule;
    private readonly Lock wakeGate = new();
    private ManualResetEventSlim? wakeEvent;
    private LineAccumulator? stdoutBuffer;
    private LineAccumulator? stderrBuffer;
    private GCHandle gcHandle;

    private WasmtimeMemory memory;
    private bool hasMemory;

    private AppInvocation? invocation;
    private CancellationToken hostCalls;
    private nint inputPtr;
    private int inputLen;
    private byte[]? outputFrame;
    private string? errorText;
    private readonly AppSecretRedaction redaction = new();
    private byte[]? pendingResponse;
    private byte[]? cachedSizeLimitJson;
    private byte[]? cachedSizeLimitMsgPack;
    private byte[]? cachedCallLimitJson;
    private byte[]? cachedCallLimitMsgPack;
    private int rejectedHostCalls;
    private int floodAborted;
    private int interrupted;
    private int epochAborted;
    private long deadlineTimestamp;
    private GuestFault? hostTrapFault;
    private string? hostTrapMessage;
    private int? procExitCode;
    private int disposed;

    public WasmStoreState(TimeProvider time, IAppHostModule? logModule)
    {
        this.time = time;
        this.logModule = logModule;
        gcHandle = GCHandle.Alloc(this, GCHandleType.Normal);
    }

    public nint HandlePointer => GCHandle.ToIntPtr(gcHandle);

    public TimeProvider Time => time;

    public IAppHostModule? LogModule => logModule;

    public AppInvocation? Invocation => invocation;

    public CancellationToken HostCalls => hostCalls;

    public nint InputPtr => inputPtr;

    public int InputLen => inputLen;

    public byte[]? OutputFrame
    {
        get => outputFrame;
        set => outputFrame = value;
    }

    public string? ErrorText
    {
        get => errorText;
        set => errorText = value;
    }

    public byte[]? PendingResponse
    {
        get => pendingResponse;
        set => pendingResponse = value;
    }

    public bool IsFloodAborted => Volatile.Read(ref floodAborted) != 0;

    public bool IsInterrupted => Volatile.Read(ref interrupted) != 0;

    public bool IsEpochAborted => Volatile.Read(ref epochAborted) != 0;

    public long DeadlineTimestamp => Volatile.Read(ref deadlineTimestamp);

    public GuestFault? HostTrapFault => hostTrapFault;

    public string? HostTrapMessage => hostTrapMessage;

    public int? ProcExitCode => procExitCode;

    public ManualResetEventSlim GetOrCreateWakeEvent()
    {
        var existing = Volatile.Read(ref wakeEvent);
        if (existing is not null)
        {
            return existing;
        }

        lock (wakeGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            wakeEvent ??= new ManualResetEventSlim(false);
            return wakeEvent;
        }
    }

    public static WasmStoreState? FromPointer(nint ptr)
    {
        if (ptr == 0)
        {
            return null;
        }

        return GCHandle.FromIntPtr(ptr).Target as WasmStoreState;
    }

    public void SetMemory(WasmtimeMemory mem)
    {
        memory = mem;
        hasMemory = true;
    }

    public void BeginInit(TimeSpan timeout)
    {
        invocation = null;
        hostCalls = CancellationToken.None;
        inputPtr = 0;
        inputLen = 0;
        outputFrame = null;
        errorText = null;
        pendingResponse = null;
        rejectedHostCalls = 0;
        Volatile.Write(ref floodAborted, 0);
        Volatile.Write(ref interrupted, 0);
        Volatile.Write(ref epochAborted, 0);
        hostTrapFault = null;
        hostTrapMessage = null;
        procExitCode = null;
        stdoutBuffer?.Reset();
        stderrBuffer?.Reset();
        Volatile.Read(ref wakeEvent)?.Reset();

        var deltaTicks = (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        Volatile.Write(ref deadlineTimestamp, Stopwatch.GetTimestamp() + Math.Max(1L, deltaTicks));
    }

    public void BeginCall(
        AppInvocation currentInvocation,
        nint framePtr,
        int frameLen,
        TimeSpan remaining,
        CancellationToken callToken)
    {
        invocation = currentInvocation;
        redaction.Attach(currentInvocation);
        hostCalls = callToken;
        inputPtr = framePtr;
        inputLen = frameLen;
        outputFrame = null;
        errorText = null;
        pendingResponse = null;
        rejectedHostCalls = 0;
        Volatile.Write(ref floodAborted, 0);
        Volatile.Write(ref epochAborted, 0);
        hostTrapFault = null;
        hostTrapMessage = null;
        procExitCode = null;
        stdoutBuffer?.Reset();
        stderrBuffer?.Reset();
        Volatile.Read(ref wakeEvent)?.Reset();

        var deltaTicks = remaining > TimeSpan.Zero
            ? (long)(remaining.TotalSeconds * Stopwatch.Frequency)
            : 0L;
        Volatile.Write(ref deadlineTimestamp, Stopwatch.GetTimestamp() + deltaTicks);
    }

    public void EndCall()
    {
        FlushLogBuffers();
        if (invocation is { } current)
        {
            AppSecretRedaction.Detach(current);
        }
        invocation = null;
        hostCalls = CancellationToken.None;
        inputPtr = 0;
        inputLen = 0;
        outputFrame = null;
        errorText = null;
        pendingResponse = null;
        hostTrapFault = null;
        hostTrapMessage = null;
        procExitCode = null;
    }

    public void ReleaseIdleManagedBuffers()
    {
        stdoutBuffer = null;
        stderrBuffer = null;
        cachedSizeLimitJson = null;
        cachedSizeLimitMsgPack = null;
        cachedCallLimitJson = null;
        cachedCallLimitMsgPack = null;
    }

    public void MarkInterrupted()
    {
        Volatile.Write(ref interrupted, 1);
        SignalWake();
    }

    public void MarkEpochAborted()
    {
        Volatile.Write(ref epochAborted, 1);
    }

    public void SignalWake()
    {
        var ev = Volatile.Read(ref wakeEvent);
        if (ev is null || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        try
        {
            ev.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void RecordHostTrap(GuestFault fault, string message)
    {
        hostTrapFault ??= fault;
        hostTrapMessage ??= message;
    }

    public void RecordProcExit(int code)
    {
        procExitCode = code;
        hostTrapFault ??= GuestFault.Reported;
        hostTrapMessage ??= $"The application exited with status {code}.";
    }

    public bool TryRecordLimitRejection()
    {
        var count = Interlocked.Increment(ref rejectedHostCalls);
        if (count <= MaxRejectedHostCalls)
        {
            return true;
        }

        Volatile.Write(ref floodAborted, 1);
        SignalWake();
        return false;
    }

    public byte[] GetOrCreateLimitFrame(AbiFormat format, bool isSizeLimit, Func<AbiFormat, bool, byte[]> factory)
    {
        if (isSizeLimit)
        {
            if (format == AbiFormat.MessagePack)
            {
                return cachedSizeLimitMsgPack ??= factory(format, true);
            }

            return cachedSizeLimitJson ??= factory(format, true);
        }

        if (format == AbiFormat.MessagePack)
        {
            return cachedCallLimitMsgPack ??= factory(format, false);
        }

        return cachedCallLimitJson ??= factory(format, false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetMemory(nint context, out byte* data, out ulong size)
    {
        if (!hasMemory)
        {
            data = null;
            size = 0;
            return false;
        }

        data = WasmtimeNative.MemoryData(context, in memory);
        size = WasmtimeNative.MemoryDataSize(context, in memory);
        return data is not null || size == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetMemorySlice(nint context, uint ptr, uint len, out Span<byte> slice)
    {
        if (!TryGetMemory(context, out var data, out var size))
        {
            slice = default;
            return false;
        }

        var end = (ulong)ptr + (ulong)len;
        if (end > size || len > int.MaxValue)
        {
            slice = default;
            return false;
        }

        slice = len == 0 ? Span<byte>.Empty : new Span<byte>(data + ptr, (int)len);
        return true;
    }

    public void WriteStdStream(int fd, ReadOnlySpan<byte> bytes)
    {
        if (invocation is null || bytes.IsEmpty)
        {
            return;
        }

        var acc = fd == 1
            ? (stdoutBuffer ??= new LineAccumulator())
            : (stderrBuffer ??= new LineAccumulator());
        var level = fd == 1 ? "info" : "error";
        acc.Append(bytes, level, EmitLogLine);
    }

    public void FlushLogBuffers()
    {
        if (invocation is null)
        {
            stdoutBuffer?.Reset();
            stderrBuffer?.Reset();
            return;
        }

        stdoutBuffer?.Flush("info", EmitLogLine);
        stderrBuffer?.Flush("error", EmitLogLine);
    }

    private void EmitLogLine(string level, string line)
    {
        var current = invocation;
        if (current is null)
        {
            return;
        }

        if (current.LogLines > AppPlatformLimits.MaxLogLines)
        {
            return;
        }

        if (logModule is null)
        {
            current.LogLines++;
            return;
        }

        try
        {
            using var doc = BuildLogMeta(level, line);
            var req = new HostRequest("write", doc.RootElement, ReadOnlyMemory<byte>.Empty);
            var vt = logModule.CallAsync(current, req, hostCalls);
            _ = vt.IsCompletedSuccessfully ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
    }

    private static System.Text.Json.JsonDocument BuildLogMeta(string level, string message)
    {
        var writerBuffer = new System.Buffers.ArrayBufferWriter<byte>(128);
        using (var writer = new System.Text.Json.Utf8JsonWriter(writerBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString("op"u8, "write"u8);
            writer.WriteString("level"u8, level);
            writer.WriteString("message"u8, message);
            writer.WriteEndObject();
        }

        return System.Text.Json.JsonDocument.Parse(writerBuffer.WrittenMemory);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lock (wakeGate)
        {
            wakeEvent?.Dispose();
            wakeEvent = null;
        }

        if (gcHandle.IsAllocated)
        {
            gcHandle.Free();
        }
    }

    private sealed class LineAccumulator
    {
        private readonly byte[] buffer = new byte[MaxLineBufferBytes];
        private int length;
        private bool droppingUntilNewline;

        public void Reset()
        {
            length = 0;
            droppingUntilNewline = false;
        }

        public void Append(ReadOnlySpan<byte> data, string level, Action<string, string> emit)
        {
            var index = 0;
            while (index < data.Length)
            {
                var nl = data[index..].IndexOf((byte)'\n');
                if (nl >= 0)
                {
                    if (!droppingUntilNewline)
                    {
                        AppendChunk(data.Slice(index, nl));
                    }

                    FlushInternal(level, emit);
                    droppingUntilNewline = false;
                    index += nl + 1;
                }
                else
                {
                    if (!droppingUntilNewline)
                    {
                        AppendChunk(data[index..]);
                    }

                    break;
                }
            }
        }

        public void Flush(string level, Action<string, string> emit)
        {
            if (length > 0)
            {
                FlushInternal(level, emit);
            }

            droppingUntilNewline = false;
        }

        private void AppendChunk(ReadOnlySpan<byte> chunk)
        {
            if (chunk.IsEmpty)
            {
                return;
            }

            var space = buffer.Length - length;
            if (chunk.Length <= space)
            {
                chunk.CopyTo(buffer.AsSpan(length));
                length += chunk.Length;
            }
            else
            {
                if (space > 0)
                {
                    chunk[..space].CopyTo(buffer.AsSpan(length));
                    length += space;
                }

                droppingUntilNewline = true;
            }
        }

        private void FlushInternal(string level, Action<string, string> emit)
        {
            var len = length;
            if (len > 0 && buffer[len - 1] == (byte)'\r')
            {
                len--;
            }

            length = 0;
            var text = len == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, len);
            emit(level, text);
        }
    }
}

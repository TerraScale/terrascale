using System.Collections.Concurrent;
using System.Security.Cryptography;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

internal sealed class ProxyHost(FrameChannel channel, long invocation, TimeProvider time) : IFunctionHost
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<HostCallResult>> pending = new();
    private long nextCall;

    public ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref nextCall);
        var waiter = new TaskCompletionSource<HostCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[call] = waiter;
        var frame = Frame.Create(FrameKind.HostCall, 0, invocation, new HostCallMessage(call, op, synchronous), requestJson);
        if (!channel.Write(frame))
        {
            _ = pending.TryRemove(call, out _);
            return ValueTask.FromResult<HostCallResult>(new HostCallRefused(false, "request_too_large", "the request does not fit in one frame"));
        }

        var registration = cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken));
        return new ValueTask<HostCallResult>(waiter.Task.ContinueWith(
            task =>
            {
                registration.Dispose();
                _ = pending.TryRemove(call, out _);
                return task.GetAwaiter().GetResult();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default));
    }

    public void Log(FunctionLogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _ = channel.Write(Frame.Create(FrameKind.Log, 0, invocation, line.ToWire()));
    }

    public DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        return new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
    }

    public void Random(Span<byte> destination) => RandomNumberGenerator.Fill(destination);

    public void Answer(HostReplyMessage reply, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (pending.TryGetValue(reply.Call, out var waiter))
        {
            _ = waiter.TrySetResult(reply.Answered
                ? new HostCallAnswer(payload.ToArray())
                : new HostCallRefused(reply.LimitExceeded, reply.Kind ?? "refused", reply.Message ?? "the host refused the call"));
        }
    }

    public void Abandon()
    {
        foreach (var waiter in pending.Values)
        {
            _ = waiter.TrySetResult(new HostCallRefused(false, "cancelled", "the invocation was cancelled"));
        }
    }
}

using System.IO.Pipelines;
using System.Threading.Channels;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal sealed class AppLiveClientSink : IDisposable
{
    private readonly record struct PendingTermination(string EventType, string Reason, TimeSpan? Retry);

    private readonly AppEdgeRequest _request;
    private readonly IAppEdgeInvoker _invoker;
    private readonly AppTenancyGate _tenancyGate;
    private readonly AppLiveOptions _options;
    private readonly RealtimeConfig _realtimeConfig;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<AppLiveFrame> _outbound;
    private readonly CoalescingSignal _reauthorize = new(singleReader: true);
    private readonly CancellationTokenSource _cts;
    private readonly Lock _termLock = new();
    private PendingTermination? _termination;
    private int _closed;
    private int _droppedSlow;
    private int _disposed;

    public AppLiveClientSink(
        AppEdgeRequest request,
        IAppEdgeInvoker invoker,
        AppTenancyGate tenancyGate,
        AppLiveOptions options,
        RealtimeConfig realtimeConfig,
        TimeProvider timeProvider,
        CancellationToken requestCancellation,
        CancellationToken stoppingCancellation)
    {
        _request = request;
        _invoker = invoker;
        _tenancyGate = tenancyGate;
        _options = options;
        _realtimeConfig = realtimeConfig;
        _timeProvider = timeProvider;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation, stoppingCancellation);
        _outbound = Channel.CreateBounded<AppLiveFrame>(new BoundedChannelOptions(Math.Max(2, options.ClientQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public AppEdgeRequest Request => _request;
    public CancellationToken Token => _cts.Token;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public bool WasDroppedSlow => Volatile.Read(ref _droppedSlow) != 0;

    public bool TryEnqueue(AppLiveFrame frame)
    {
        if (IsClosed)
        {
            return false;
        }

        if (_outbound.Writer.TryWrite(frame))
        {
            return true;
        }

        DropSlowClient();
        return false;
    }

    public void DropSlowClient()
    {
        Volatile.Write(ref _droppedSlow, 1);
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _outbound.Writer.TryComplete();
            _reauthorize.Complete();
            CancelQuietly();
        }
    }

    public void Terminate(string eventType, string reason)
    {
        TimeSpan? retry = string.Equals(eventType, RealtimeEventTypes.Shutdown, StringComparison.Ordinal)
            ? _realtimeConfig.ShutdownRetry
            : null;
        lock (_termLock)
        {
            _termination ??= new PendingTermination(eventType, reason, retry);
        }

        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _outbound.Writer.TryComplete();
            _reauthorize.Complete();
        }
    }

    public void RequestReauthorization()
    {
        if (!IsClosed)
        {
            _reauthorize.Set();
        }
    }

    public async ValueTask<bool> WriteInitialAsync(ReadOnlyMemory<byte> initialBytes, CancellationToken cancellationToken)
    {
        var payload = initialBytes.IsEmpty ? AppLiveWire.OpenComment : initialBytes;
        return await WriteAndFlushAsync(payload, _options.SlowClientFlushTimeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task RunAsync()
    {
        var ct = _cts.Token;
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writeTask = WriteLoopAsync(loopCts.Token);
        var reauthTask = ReauthorizeLoopAsync(loopCts.Token);
        try
        {
            await writeTask.ConfigureAwait(false);
        }
        finally
        {
            await loopCts.CancelAsync().ConfigureAwait(false);
            await IgnoreAsync(reauthTask).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _closed, 1);
        _outbound.Writer.TryComplete();
        _reauthorize.Complete();
        CancelQuietly();
        _cts.Dispose();
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var heartbeatTimer = new PeriodicTimer(_options.HeartbeatInterval, _timeProvider);
            Task<bool>? readTask = null;
            Task<bool>? beatTask = null;

            while (!cancellationToken.IsCancellationRequested)
            {
                readTask ??= _outbound.Reader.WaitToReadAsync(cancellationToken).AsTask();
                beatTask ??= heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                var completed = await Task.WhenAny(readTask, beatTask).ConfigureAwait(false);

                if (ReferenceEquals(completed, beatTask))
                {
                    beatTask = null;
                    if (!await completed.ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!await WriteAndFlushAsync(AppLiveWire.HeartbeatComment, _options.SlowClientFlushTimeout, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                readTask = null;
                var hasMore = await completed.ConfigureAwait(false);
                while (_outbound.Reader.TryRead(out var frame))
                {
                    if (!frame.Bytes.IsEmpty)
                    {
                        if (!await WriteAndFlushAsync(frame.Bytes, _options.SlowClientFlushTimeout, cancellationToken).ConfigureAwait(false))
                        {
                            return;
                        }
                    }

                    if (frame.CloseAfter)
                    {
                        Interlocked.Exchange(ref _closed, 1);
                        _outbound.Writer.TryComplete();
                        return;
                    }
                }

                if (!hasMore)
                {
                    break;
                }
            }

            if (!WasDroppedSlow && GetTermination() is { } term && !_request.Http.RequestAborted.IsCancellationRequested)
            {
                var bytes = AppLiveWire.EncodeTerminationEvent(term.EventType, term.Reason, term.Retry);
                await WriteAndFlushAsync(bytes, _options.TerminalFlushTimeout, _request.Http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            DropSlowClient();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReauthorizeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var interval = _options.EffectiveReauthorizeInterval(_realtimeConfig);
            using var timer = new PeriodicTimer(interval, _timeProvider);
            Task<bool>? tick = null;
            Task<bool>? requested = null;

            while (!IsClosed && !cancellationToken.IsCancellationRequested)
            {
                tick ??= timer.WaitForNextTickAsync(cancellationToken).AsTask();
                requested ??= _reauthorize.WaitForSignalAsync(cancellationToken).AsTask();
                var completed = await Task.WhenAny(tick, requested).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (ReferenceEquals(completed, tick))
                {
                    tick = null;
                    if (!await completed.ConfigureAwait(false))
                    {
                        return;
                    }
                }
                else
                {
                    requested = null;
                    if (!await completed.ConfigureAwait(false))
                    {
                        return;
                    }

                    _reauthorize.Drain();
                }

                if (IsClosed)
                {
                    return;
                }

                var reason = await _invoker.RevocationReasonAsync(_request, cancellationToken).ConfigureAwait(false);
                if (reason is not null)
                {
                    Terminate(RealtimeEventTypes.Revoked, reason);
                    return;
                }

                var tenancyOk = await _tenancyGate.CheckAsync(_request.Key, _request.Manifest, _request.Tenant, cancellationToken).ConfigureAwait(false) switch
                {
                    AppTenancyAllowed => true,
                    AppTenantRequired or AppFeatureOff => false,
                };
                if (!tenancyOk)
                {
                    Terminate(RealtimeEventTypes.Revoked, "tenant_access_revoked");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Terminate(RealtimeEventTypes.Revoked, "reauthorization_failed");
        }
    }

    private async ValueTask<bool> WriteAndFlushAsync(ReadOnlyMemory<byte> payload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var flushDeadline = new CancellationTokenSource(timeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, flushDeadline.Token);
        try
        {
            var writer = _request.Http.Response.BodyWriter;
            WriteSpan(writer, payload.Span);
            var flushed = await writer.FlushAsync(linked.Token).ConfigureAwait(false);
            if (flushed.IsCompleted || flushed.IsCanceled)
            {
                DropSlowClient();
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (flushDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            DropSlowClient();
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (IOException)
        {
            DropSlowClient();
            return false;
        }
    }

    private static void WriteSpan(PipeWriter writer, ReadOnlySpan<byte> source)
    {
        var dest = writer.GetSpan(source.Length);
        source.CopyTo(dest);
        writer.Advance(source.Length);
    }

    private PendingTermination? GetTermination()
    {
        lock (_termLock)
        {
            return _termination;
        }
    }

    private void CancelQuietly()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}

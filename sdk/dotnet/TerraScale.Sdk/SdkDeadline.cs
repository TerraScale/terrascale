using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

namespace TerraScale.Sdk;

internal sealed record SdkPolicy(int MaxAttempts, TimeSpan Timeout, TimeSpan NoProgressTimeout)
{
    public const int DefaultMaxAttempts = 3;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultNoProgressTimeout = TimeSpan.FromSeconds(60);

    public static SdkPolicy Default { get; } = new(DefaultMaxAttempts, DefaultTimeout, DefaultNoProgressTimeout);

    public static SdkPolicy Create(int maxAttempts, TimeSpan timeout, TimeSpan noProgressTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ValidateWindow(timeout);
        ValidateWindow(noProgressTimeout);
        return new SdkPolicy(maxAttempts, timeout, noProgressTimeout);
    }

    public SdkPolicy With(TerraScaleRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Create(
            options.MaxAttempts ?? MaxAttempts,
            options.Timeout ?? Timeout,
            options.NoProgressTimeout ?? NoProgressTimeout);
    }

    public TimeSpan WindowOf(SdkDuration duration) => duration == SdkDuration.Json ? Timeout : NoProgressTimeout;

    private static void ValidateWindow(TimeSpan window)
    {
        if (window != System.Threading.Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        }
    }
}

internal sealed class SdkDeadline : IDisposable
{
    private const int MaxPooledTimers = 64;

    private static readonly ConcurrentBag<CancellationTokenSource> TimerPool = [];
    private static int s_pooledTimers;

    private readonly TimeProvider _time;
    private readonly CancellationToken _caller;
    private readonly long _started;
    private CancellationTokenSource? _timer;
    private CancellationTokenSource? _linked;
    private bool _timedOut;
    private int _disposed;

    public SdkDeadline(TimeProvider time, SdkDuration duration, TimeSpan window, CancellationToken caller)
    {
        _time = time;
        _caller = caller;
        Duration = duration;
        Window = window;
        _started = time.GetTimestamp();
        (_timer, _linked) = Arm();
    }

    public SdkDuration Duration { get; }

    public TimeSpan Window { get; }

    public CancellationToken Token => _linked?.Token ?? _timer?.Token ?? _caller;

    public bool TimedOut => _timedOut || (_timer?.IsCancellationRequested ?? false);

    private bool Enabled => Window > TimeSpan.Zero && Window != Timeout.InfiniteTimeSpan;

    private bool CanPoolTimer => Duration == SdkDuration.Json && ReferenceEquals(_time, TimeProvider.System);

    public void Touch()
    {
        if (Duration != SdkDuration.Long || _timer is not { } timer || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        try
        {
            timer.CancelAfter(Window);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public bool TryRearm()
    {
        if (_timer is null || !_timer.IsCancellationRequested)
        {
            return true;
        }
        if (Duration == SdkDuration.Json)
        {
            return false;
        }
        Release();
        _timedOut = false;
        (_timer, _linked) = Arm();
        return true;
    }

    public bool Allows(TimeSpan delay) =>
        Duration == SdkDuration.Long || !Enabled || _time.GetElapsedTime(_started) + delay < Window;

    public string Describe() => Duration == SdkDuration.Json
        ? string.Create(CultureInfo.InvariantCulture, $"did not complete within {Window.TotalSeconds:0.###}s")
        : string.Create(CultureInfo.InvariantCulture, $"made no progress for {Window.TotalSeconds:0.###}s");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release();
        }
    }

    private (CancellationTokenSource? Timer, CancellationTokenSource? Linked) Arm()
    {
        if (!Enabled)
        {
            return (null, null);
        }
        var timer = CanPoolTimer
            ? RentSystemTimer(Window)
            : new CancellationTokenSource(Window, _time);
        if (!_caller.CanBeCanceled)
        {
            return (timer, null);
        }
        try
        {
            return (timer, CancellationTokenSource.CreateLinkedTokenSource(_caller, timer.Token));
        }
        catch
        {
            ReleaseTimer(timer);
            throw;
        }
    }

    private void Release()
    {
        _linked?.Dispose();
        _linked = null;
        if (_timer is { } timer)
        {
            _timedOut |= timer.IsCancellationRequested;
            _timer = null;
            ReleaseTimer(timer);
        }
    }

    private void ReleaseTimer(CancellationTokenSource timer)
    {
        if (CanPoolTimer && Volatile.Read(ref s_pooledTimers) < MaxPooledTimers && timer.TryReset())
        {
            if (Interlocked.Increment(ref s_pooledTimers) <= MaxPooledTimers)
            {
                TimerPool.Add(timer);
                return;
            }
            Interlocked.Decrement(ref s_pooledTimers);
        }
        timer.Dispose();
    }

    private static CancellationTokenSource RentSystemTimer(TimeSpan window)
    {
        if (TimerPool.TryTake(out var cts))
        {
            Interlocked.Decrement(ref s_pooledTimers);
            try
            {
                cts.CancelAfter(window);
                return cts;
            }
            catch
            {
                cts.Dispose();
                throw;
            }
        }
        return new CancellationTokenSource(window);
    }
}

internal sealed class ProgressContent : HttpContent
{
    private readonly HttpContent _inner;
    private readonly SdkDeadline _deadline;

    public ProgressContent(HttpContent inner, SdkDeadline deadline)
    {
        _inner = inner;
        _deadline = deadline;
        foreach (var header in inner.Headers.NonValidated)
        {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        _inner.CopyToAsync(new ProgressStream(stream, _deadline, ownsDeadline: false), context, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        if (_inner.Headers.ContentLength is { } known)
        {
            length = known;
            return true;
        }
        length = 0;
        return false;
    }
}

internal sealed class ProgressStream(Stream inner, SdkDeadline deadline, bool ownsDeadline) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        deadline.Touch();
        return inner.Read(buffer, offset, count);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        deadline.Touch();
        if (!cancellationToken.CanBeCanceled)
        {
            try
            {
                return await inner.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (deadline.TimedOut)
            {
                throw Stalled(ex);
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.TimedOut && !cancellationToken.IsCancellationRequested)
        {
            throw Stalled(ex);
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        deadline.Touch();
        inner.Write(buffer, offset, count);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        deadline.Touch();
        if (!cancellationToken.CanBeCanceled)
        {
            try
            {
                await inner.WriteAsync(buffer, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException ex) when (deadline.TimedOut)
            {
                throw Stalled(ex);
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await inner.WriteAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.TimedOut && !cancellationToken.IsCancellationRequested)
        {
            throw Stalled(ex);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && ownsDeadline)
        {
            inner.Dispose();
            deadline.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (ownsDeadline)
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            deadline.Dispose();
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private IOException Stalled(OperationCanceledException cause) =>
        new($"The transfer {deadline.Describe()}.", new TimeoutException(cause.Message, cause));
}

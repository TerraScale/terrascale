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
    private readonly TimeProvider _time;
    private readonly CancellationToken _caller;
    private readonly long _started;
    private CancellationTokenSource _timer;
    private CancellationTokenSource _linked;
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

    public CancellationToken Token => _linked.Token;

    public bool TimedOut => _timer.IsCancellationRequested;

    private bool Enabled => Window > TimeSpan.Zero && Window != Timeout.InfiniteTimeSpan;

    public void Touch()
    {
        if (Duration != SdkDuration.Long || !Enabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        try
        {
            _timer.CancelAfter(Window);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public bool TryRearm()
    {
        if (!_timer.IsCancellationRequested)
        {
            return true;
        }
        if (Duration == SdkDuration.Json)
        {
            return false;
        }
        _linked.Dispose();
        _timer.Dispose();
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
            _linked.Dispose();
            _timer.Dispose();
        }
    }

    private (CancellationTokenSource Timer, CancellationTokenSource Linked) Arm()
    {
        var timer = Enabled ? new CancellationTokenSource(Window, _time) : new CancellationTokenSource();
        return (timer, CancellationTokenSource.CreateLinkedTokenSource(_caller, timer.Token));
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

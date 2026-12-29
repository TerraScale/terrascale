using Microsoft.AspNetCore.Connections;
using TerraScale.Server.Features.Billing;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

internal sealed class ClientUploadAbortedException(int statusCode, string message, Exception inner)
    : Exception(message, inner)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class StorageLimitExceededException(PlanLimitExceeded exceeded)
    : Exception(exceeded.Resource)
{
    public PlanLimitExceeded Exceeded { get; } = exceeded;
}

internal sealed class StorageReservationErrorException(BillingStorageError error)
    : Exception(error.Message)
{
    public BillingStorageError Error { get; } = error;
}

internal sealed class ClientAbortDetectingStream(Stream inner, bool leaveOpen = true) : ForwardReadStream
{
    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return _inner.Read(buffer);
        }
        catch (BadHttpRequestException ex)
        {
            throw new ClientUploadAbortedException(ex.StatusCode, ex.Message, ex);
        }
        catch (ConnectionResetException ex)
        {
            throw new ClientUploadAbortedException(
                StatusCodes.Status499ClientClosedRequest,
                string.IsNullOrEmpty(ex.Message) ? "Client disconnected before the upload completed." : ex.Message,
                ex);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex)
        {
            throw new ClientUploadAbortedException(ex.StatusCode, ex.Message, ex);
        }
        catch (ConnectionResetException ex)
        {
            throw new ClientUploadAbortedException(
                StatusCodes.Status499ClientClosedRequest,
                string.IsNullOrEmpty(ex.Message) ? "Client disconnected before the upload completed." : ex.Message,
                ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!leaveOpen)
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class QuotaReservingStream : ForwardReadStream
{
    public const long SliceBytes = 8L * 1024 * 1024;

    private readonly Stream _inner;
    private readonly BillingStore _billingStore;
    private readonly string _ownerId;
    private readonly string _projectId;
    private readonly long _maxObjectBytes;
    private readonly bool _leaveOpen;
    private readonly List<StorageReservation> _reservations;
    private long _reservedBytes;
    private long _bytesRead;
    private bool _disposed;

    public QuotaReservingStream(
        Stream inner,
        BillingStore billingStore,
        string ownerId,
        string projectId,
        long maxObjectBytes,
        StorageReservation initialReservation,
        bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(billingStore);
        ArgumentException.ThrowIfNullOrEmpty(ownerId);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentOutOfRangeException.ThrowIfNegative(maxObjectBytes);
        ArgumentNullException.ThrowIfNull(initialReservation);
        _inner = inner;
        _billingStore = billingStore;
        _ownerId = ownerId;
        _projectId = projectId;
        _maxObjectBytes = maxObjectBytes;
        _leaveOpen = leaveOpen;
        _reservations = [initialReservation];
        _reservedBytes = initialReservation.Bytes;
    }

    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        if (read > 0)
        {
            EnsureReservedAsync(read, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            await EnsureReservedAsync(read, cancellationToken).ConfigureAwait(false);
        }

        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                ReleaseReservations();
                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                ReleaseReservations();
                if (!_leaveOpen)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask EnsureReservedAsync(int read, CancellationToken cancellationToken)
    {
        _bytesRead += read;
        if (_bytesRead <= _reservedBytes || _reservedBytes >= _maxObjectBytes)
        {
            return;
        }

        var target = Math.Min(_bytesRead, _maxObjectBytes);
        while (_reservedBytes < target)
        {
            var deficit = target - _reservedBytes;
            var remainingCap = _maxObjectBytes - _reservedBytes;
            var sliceBytes = Math.Min(remainingCap, Math.Max(SliceBytes, deficit));
            var outcome = await _billingStore.ReserveStorageAsync(_ownerId, _projectId, sliceBytes, 0L, cancellationToken)
                .ConfigureAwait(false);
            switch (outcome)
            {
                case StorageReservation reservation:
                    _reservations.Add(reservation);
                    _reservedBytes += reservation.Bytes;
                    break;
                case PlanLimitExceeded exceeded:
                    var available = exceeded.Limit - exceeded.Used;
                    if (sliceBytes > deficit && available >= deficit)
                    {
                        var fallback = await _billingStore.ReserveStorageAsync(_ownerId, _projectId, available, 0L, cancellationToken)
                            .ConfigureAwait(false);
                        switch (fallback)
                        {
                            case StorageReservation fallbackReservation:
                                _reservations.Add(fallbackReservation);
                                _reservedBytes += fallbackReservation.Bytes;
                                continue;
                            case PlanLimitExceeded fallbackExceeded:
                                throw new StorageLimitExceededException(fallbackExceeded);
                            case BillingStorageError fallbackError:
                                throw new StorageReservationErrorException(fallbackError);
                        }
                    }

                    throw new StorageLimitExceededException(exceeded);
                case BillingStorageError error:
                    throw new StorageReservationErrorException(error);
            }
        }
    }

    private void ReleaseReservations()
    {
        for (var i = _reservations.Count - 1; i >= 0; i--)
        {
            _reservations[i].Dispose();
        }

        _reservations.Clear();
    }
}

internal sealed class UploadCacheCaptureStream : ForwardReadStream
{
    private readonly Stream _inner;
    private readonly int _maxBytes;
    private MemoryStream? _buffer;
    private bool _overflowed;
    private bool _disposed;

    public UploadCacheCaptureStream(Stream inner, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _inner = inner;
        _maxBytes = maxBytes;
    }

    public bool Overflowed => _overflowed;

    public long CapturedLength => _overflowed || _buffer is null ? 0L : _buffer.Length;

    public bool TryGetWrittenMemory(out ReadOnlyMemory<byte> memory)
    {
        if (!_overflowed && _buffer is { Length: > 0 } buffer && buffer.TryGetBuffer(out var segment))
        {
            memory = segment.AsMemory();
            return true;
        }

        memory = default;
        return false;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        if (read > 0)
        {
            Capture(buffer[..read]);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            Capture(buffer.Span[..read]);
        }

        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _buffer?.Dispose();
                _buffer = null;
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                if (_buffer is not null)
                {
                    await _buffer.DisposeAsync().ConfigureAwait(false);
                    _buffer = null;
                }
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Capture(ReadOnlySpan<byte> chunk)
    {
        if (_overflowed)
        {
            return;
        }

        var current = _buffer?.Length ?? 0L;
        if (chunk.Length > _maxBytes - current)
        {
            _overflowed = true;
            _buffer?.Dispose();
            _buffer = null;
            return;
        }

        _buffer ??= new MemoryStream(Math.Min(_maxBytes, Math.Max(4096, chunk.Length)));
        _buffer.Write(chunk);
    }
}

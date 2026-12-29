using Microsoft.AspNetCore.Connections;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Uploads;

internal enum UploadBodyFailure
{
    None,
    TimedOut,
    TooLarge,
    ClientDisconnected,
}

internal sealed class AppUploadBodyStream(Stream inner, long maxBytes, TimeProvider time) : Stream
{
    public static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(10);

    private long _bytesRead;
    private TimeSpan _patience = MaxSilence;

    public UploadBodyFailure Failure { get; private set; }

    public string? FailureMessage { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource(_patience, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var started = time.GetTimestamp();
        int count;
        try
        {
            count = await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Failure = UploadBodyFailure.TimedOut;
            FailureMessage = "The request body was not received in time.";
            throw new BadHttpRequestException(FailureMessage, StatusCodes.Status408RequestTimeout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Failure = UploadBodyFailure.ClientDisconnected;
            FailureMessage = "Client disconnected before the upload completed.";
            throw;
        }
        catch (BadHttpRequestException ex)
        {
            Failure = ex.StatusCode switch
            {
                StatusCodes.Status408RequestTimeout => UploadBodyFailure.TimedOut,
                StatusCodes.Status413PayloadTooLarge => UploadBodyFailure.TooLarge,
                _ => UploadBodyFailure.ClientDisconnected,
            };
            FailureMessage = ex.Message;
            throw;
        }
        catch (ConnectionResetException ex)
        {
            Failure = UploadBodyFailure.ClientDisconnected;
            FailureMessage = string.IsNullOrEmpty(ex.Message) ? "Client disconnected before the upload completed." : ex.Message;
            throw;
        }
        catch (IOException ex)
        {
            Failure = UploadBodyFailure.ClientDisconnected;
            FailureMessage = string.IsNullOrEmpty(ex.Message) ? "Client disconnected before the upload completed." : ex.Message;
            throw;
        }

        if (count == 0)
        {
            return 0;
        }

        var left = _patience - time.GetElapsedTime(started) + TimeSpan.FromSeconds((double)count / LargeWriteAdmission.MinBodyBytesPerSecond);
        _patience = left < TimeSpan.Zero ? TimeSpan.Zero : left < MaxSilence ? left : MaxSilence;

        if (_bytesRead > maxBytes - count)
        {
            Failure = UploadBodyFailure.TooLarge;
            FailureMessage = "The upload exceeds the allowed request size.";
            throw new BadHttpRequestException(FailureMessage, StatusCodes.Status413PayloadTooLarge);
        }

        _bytesRead += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }
}

internal sealed class PrefixedReadStream(byte[] prefix, int prefixLength, Stream inner) : Stream
{
    private int _offset;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_offset < prefixLength)
        {
            var count = Math.Min(buffer.Length, prefixLength - _offset);
            prefix.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return count;
        }

        return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_offset < prefixLength)
        {
            var copied = Math.Min(count, prefixLength - _offset);
            prefix.AsSpan(_offset, copied).CopyTo(buffer.AsSpan(offset, copied));
            _offset += copied;
            return copied;
        }

        return inner.Read(buffer, offset, count);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }
}

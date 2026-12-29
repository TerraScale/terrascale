using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Infrastructure;

public sealed class LargeWriteAdmissionMiddleware(RequestDelegate next, LargeWriteAdmission admission, DatabaseAccess dbAccess, TimeProvider time)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength is <= RequestBodyLimits.GlobalBytes
            || !LargeWrites.IsLargeWriteRoute(request.Method, request.Path.Value ?? string.Empty))
        {
            await next(context);
            return;
        }

        var original = request.Body;
        await using var body = new LargeBodyStream(original, admission, time, () => AdmitAsync(context));
        try
        {
            if (request.ContentLength is not null && await body.BecomeLargeAsync())
            {
                await body.Refusal!.ExecuteAsync(context);
                return;
            }

            request.Body = body;
            await next(context);
        }
        catch (BadHttpRequestException) when (body.Refusal is not null && !context.Response.HasStarted)
        {
            await body.Refusal.ExecuteAsync(context);
        }
        finally
        {
            request.Body = original;
        }
    }

    private async ValueTask<IResult?> AdmitAsync(HttpContext context)
    {
        LargeWrites.MarkLargeBody(context);
        return await dbAccess.AuthorizeAsync(context, context.RequestAborted) switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase => null,
        };
    }
}

internal sealed class LargeBodyStream(Stream inner, LargeWriteAdmission admission, TimeProvider time, Func<ValueTask<IResult?>> admit) : Stream
{
    private const long ReservedPerChunk = (long)LargeWriteAdmission.ChunkBytes * LargeWriteAdmission.MemoryFactor;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    private bool _large;
    private long _read;
    private long _readWhenLarge;
    private long _reserved;
    private TimeSpan _receiving;

    public IResult? Refusal { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public async ValueTask<bool> BecomeLargeAsync()
    {
        _large = true;
        _readWhenLarge = _read;
        Refusal = await admit();
        return Refusal is not null;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = _large ? await ReadInTimeAsync(buffer, cancellationToken) : await inner.ReadAsync(buffer, cancellationToken);
        _read += count;
        if (!_large && _read > RequestBodyLimits.GlobalBytes && await BecomeLargeAsync())
        {
            throw new BadHttpRequestException("The large request body was refused.");
        }

        while (_large && _reserved < (_read + LargeWriteAdmission.ChunkBytes - 1) / LargeWriteAdmission.ChunkBytes * ReservedPerChunk)
        {
            if (!await admission.TryReserveAsync(this, ReservedPerChunk, cancellationToken))
            {
                Refusal = LargeWrites.Busy(new LargeWriteBusy("Too many large writes are being received by this server right now."));
                throw new BadHttpRequestException("The large request body was refused.");
            }

            _reserved += ReservedPerChunk;
        }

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

    private async ValueTask<int> ReadInTimeAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var allowed = Grace + TimeSpan.FromSeconds((double)(_read - _readWhenLarge) / LargeWriteAdmission.MinBodyBytesPerSecond) - _receiving;
        using var limit = new CancellationTokenSource(allowed > TimeSpan.Zero ? allowed : TimeSpan.Zero, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var started = time.GetTimestamp();
        try
        {
            return await inner.ReadAsync(buffer, linked.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BadHttpRequestException("The request body was not received in time.", StatusCodes.Status408RequestTimeout);
        }
        finally
        {
            _receiving += time.GetElapsedTime(started);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (_large)
        {
            admission.Release(this, _reserved);
            _large = false;
        }

        base.Dispose(disposing);
    }
}

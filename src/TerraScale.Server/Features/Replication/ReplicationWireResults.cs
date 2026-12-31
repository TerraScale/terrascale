namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationPayloadResult(
    EncodedReplicationPayload payload,
    ReplicationWireKind kind,
    ReplicationWireMetrics metrics,
    bool binaryAck = false) : IResult
{
    public static ReplicationPayloadResult Create<T>(
        HttpContext context,
        T value,
        ReplicationWireKind kind,
        ReplicationWireMetrics metrics)
    {
        var compress = ReplicationCompression.AcceptsZstd(context.Request.Headers.AcceptEncoding);
        if (value is ReplicationPushResponse or ReplicationPushBatchResponse
            && context.Request.Headers[ReplicationAck.Header] == "1" && ReplicationAck.Encode(value) is { } ack)
        {
            var body = compress && ReplicationCompression.TryCompressSmaller(ack, out var wire) ? wire : ack;
            return new(new EncodedReplicationPayload(body, ack.Length), kind, metrics, binaryAck: true);
        }

        return new(ReplicationCompression.EncodeJson(value, compress), kind, metrics);
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = binaryAck ? ReplicationAck.MediaType : "application/json";
        if (!binaryAck)
        {
            response.Headers.Vary = "Accept-Encoding";
            response.Headers[ReplicationCompression.SupportedEncodingsHeader] = ReplicationCompression.SupportedEncodingsValue;
        }
        else
        {
            response.Headers.CacheControl = "no-store";
        }

        var body = payload.WirePayload;
        if (payload.Compressed)
        {
            response.Headers.ContentEncoding = ReplicationCompression.Encoding;
        }

        response.ContentLength = body.Length;
        metrics.RecordSent(kind, payload.RawLength, body.Length);
        await response.Body.WriteAsync(body, httpContext.RequestAborted);
        if (binaryAck) { metrics.RecordBinaryAcknowledgement(); }
    }
}

public sealed class ReplicationStreamResult(
    Stream source,
    long length,
    bool compress,
    ReplicationWireKind kind,
    ReplicationWireMetrics metrics,
    IAsyncDisposable? owner = null) : IResult
{
    private const int BufferBytes = 81920;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        await using var lifetime = owner ?? (IAsyncDisposable)source;
        var response = httpContext.Response;
        var cancellationToken = httpContext.RequestAborted;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/octet-stream";
        response.Headers.Vary = "Accept-Encoding";
        if (!compress)
        {
            response.ContentLength = length;
            await source.CopyToAsync(response.Body, BufferBytes, cancellationToken);
            metrics.RecordSent(kind, length, length);
            return;
        }

        response.Headers.ContentEncoding = ReplicationCompression.Encoding;
        await using var counting = new CountingStream(response.Body);
        await using (var encoder = ReplicationCompression.CreateCompressionStream(counting))
        {
            await source.CopyToAsync(encoder, BufferBytes, cancellationToken);
        }

        metrics.RecordSent(kind, length, counting.BytesWritten);
    }
}

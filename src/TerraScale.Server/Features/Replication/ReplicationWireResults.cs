using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationPayloadResult(
    byte[] json,
    bool acceptsZstd,
    ReplicationWireKind kind,
    ReplicationWireMetrics metrics) : IResult
{
    public static ReplicationPayloadResult Create<T>(
        HttpContext context,
        T value,
        JsonTypeInfo<T> typeInfo,
        ReplicationWireKind kind,
        ReplicationWireMetrics metrics) =>
        new(
            JsonSerializer.SerializeToUtf8Bytes(value, typeInfo),
            ReplicationCompression.AcceptsZstd(context.Request.Headers.AcceptEncoding),
            kind,
            metrics);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers.Vary = "Accept-Encoding";
        var body = json;
        if (acceptsZstd && ReplicationCompression.TryCompressSmaller(json, out var compressed))
        {
            body = compressed;
        }

        if (!ReferenceEquals(body, json))
        {
            response.Headers.ContentEncoding = ReplicationCompression.Encoding;
        }

        response.ContentLength = body.Length;
        metrics.RecordSent(kind, json.Length, body.Length);
        await response.Body.WriteAsync(body, httpContext.RequestAborted);
    }
}

public sealed class ReplicationStreamResult(
    Stream source,
    long length,
    bool compress,
    ReplicationWireKind kind,
    ReplicationWireMetrics metrics) : IResult
{
    private const int BufferBytes = 81920;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        await using (source)
        {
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
}
